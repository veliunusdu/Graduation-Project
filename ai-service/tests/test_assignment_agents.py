import json

import pytest
from pydantic import ValidationError

from agents.author import DraftRequest, draft
from agents.chat import AgentError
from agents.reviewer import ReviewRequest, _library_schema_gap, review
from config.settings import settings
from schemas.context import AgentContext
from schemas.document import ChunkMetadata, RetrievalResult, RetrievedChunk


def context():
    return AgentContext(course_id=7, education_level="University", grade_level=2)


def hit(chunk_id="c1", course_id=7, score=0.9, text="Primary keys identify a row."):
    return RetrievedChunk(
        text=text,
        score=score,
        metadata=ChunkMetadata(
            course_id=course_id,
            education_level="University",
            grade_level=2,
            material_id=3,
            page_number=1,
            chunk_id=chunk_id,
        ),
    )


def retrieve(result):
    return lambda request: result


def generated_fields(source_id="c1", difficulty="Advanced"):
    return {
        "title": "Primary keys",
        "description": "Explain how a primary key identifies a row.",
        "difficulty": difficulty,
        "learning_objectives": ["Identify primary keys."],
        "requirements": [{"title": "Identify a key", "description": "Choose a unique column.", "weight": 100}],
        "rubric": [{"criterion": "Accuracy", "description": "Explain uniqueness.", "points": 100}],
        "source_ids": [source_id],
    }


def test_draft_without_sources_never_calls_model(monkeypatch):
    monkeypatch.setattr("agents.chat.requests.post", lambda *a, **k: (_ for _ in ()).throw(AssertionError("model called")))
    result = draft(DraftRequest(topic="Keys", context=context()), retrieve=retrieve(RetrievalResult(question="Keys", course_id=7, top_k=5, results=[])))
    assert result.status == "no_source"


def test_draft_rejects_unknown_source_ids(monkeypatch):
    class Response:
        def raise_for_status(self):
            pass
        def json(self):
            return {"done": True, "done_reason": "stop", "message": {"content": json.dumps(
                generated_fields(source_id="other", difficulty="Beginner")
            )}}
    monkeypatch.setattr("agents.chat.requests.post", lambda *a, **k: Response())
    with pytest.raises(AgentError):
        draft(DraftRequest(topic="Keys", context=context()), retrieve=retrieve(RetrievalResult(question="Keys", course_id=7, top_k=5, results=[hit()])))


def test_draft_uses_installed_chat_model_and_course_sources(monkeypatch):
    captured = {}

    class Response:
        def raise_for_status(self):
            pass
        def json(self):
            return {"done": True, "done_reason": "stop", "message": {"content": json.dumps(generated_fields())}}

    def post(url, json, timeout):
        captured.update(url=url, payload=json, timeout=timeout)
        return Response()

    monkeypatch.setattr("agents.chat.requests.post", post)
    result = draft(DraftRequest(topic="Keys", context=context(), difficulty="Advanced"), retrieve=retrieve(RetrievalResult(question="Keys", course_id=7, top_k=5, results=[hit(), hit("foreign", course_id=8)])))
    assert result.status == "drafted"
    assert result.source_ids == ["c1"]
    assert result.difficulty == "Advanced"
    assert result.learning_objectives == ["Identify primary keys."]
    assert result.requirements[0].weight == 100
    assert result.rubric[0].points == 100
    assert json.loads(captured["payload"]["messages"][1]["content"])["difficulty"] == "Advanced"
    assert captured["payload"]["model"] == settings.TUTOR_MODEL == "qwen3:1.7b"
    assert "Primary keys identify a row." in captured["payload"]["messages"][1]["content"]
    assert "foreign" not in captured["payload"]["messages"][1]["content"]


def test_review_without_sources_never_calls_model(monkeypatch):
    monkeypatch.setattr("agents.chat.requests.post", lambda *a, **k: (_ for _ in ()).throw(AssertionError("model called")))
    result = review(ReviewRequest(title="Keys", description="Explain a key.", context=context()), retrieve=retrieve(RetrievalResult(question="Keys", course_id=7, top_k=5, results=[hit(score=0.2)])))
    assert result.status == "no_source"


def run_review(monkeypatch, proposed, confirmation=None, **assignment):
    calls = []

    def complete(schema, system, prompt, **options):
        calls.append(json.loads(prompt))
        return schema.model_validate(proposed if len(calls) == 1 else {"supported": confirmation})

    monkeypatch.setattr("agents.reviewer.complete_json", complete)
    request = ReviewRequest(title="Library", description="Create Books and Loans. List books and their authors.",
                            context=context(), **assignment)
    sources = RetrievalResult(question="Library", course_id=7, top_k=5, results=[
        hit(text="A title can have several authors."), hit("foreign", course_id=8),
    ])
    return review(request, retrieve=retrieve(sources)), calls


def finding(course=None):
    return {
        "issue": "Clarify where the author information for the requested list comes from.",
        "assignment": {"section": "description", "quote": "List books and their authors."},
        "course": course,
    }


def test_review_ready_needs_no_findings_and_sees_full_saved_text(monkeypatch):
    result, calls = run_review(
        monkeypatch, {"status": "ready", "findings": []}, learning_objectives="Model a catalogue.",
        requirements=[{"title": "Authors", "description": "Store the author in Books.Author.", "weight": 100}],
        rubric=[{"criterion": "Author list", "description": "List titles and authors.", "points": 100}],
        attachment_count=1,
    )
    assert result.status == "ready" and not result.findings and not result.finding_evidence
    assert len(calls) == 1
    assert "Books.Author" in calls[0]["assignment_sections"]["requirement_1"]
    assert "List titles and authors." in calls[0]["assignment_sections"]["rubric_1"]
    assert calls[0]["assignment_sections"]["learning_objectives"] == "Model a catalogue."
    assert calls[0]["unread_assignment_attachments"] == 1


def test_review_returns_verified_quotes_and_real_course_metadata(monkeypatch):
    issue = finding({"section": "source_1", "quote": "A title can have several authors."})
    result, calls = run_review(monkeypatch, {"status": "revise", "findings": [issue]}, [True])
    assert result.status == "revise"
    assert result.findings == [issue["issue"]]
    assert result.source_ids == ["c1"]
    assert result.finding_evidence[0].assignment_quote == "List books and their authors."
    assert result.finding_evidence[0].course.model_dump() == {
        "source_id": "c1", "material_id": 3, "page_number": 1, "quote": "A title can have several authors.",
    }
    assert calls[0]["course_excerpts"] == {"source_1": "A title can have several authors."}


@pytest.mark.parametrize("reference", [
    {"section": "source_99", "quote": "A title can have several authors."},
    {"section": "source_1", "quote": "You must add BookAuthors."},
])
def test_review_never_publishes_invalid_course_evidence(monkeypatch, reference):
    result, calls = run_review(monkeypatch, {"status": "revise", "findings": [finding(reference)]})
    assert result.status == "no_source" and not result.findings
    assert len(calls) == 1


def test_review_never_publishes_invented_assignment_quote(monkeypatch):
    issue = finding()
    issue["assignment"]["quote"] = "Create Authors and BookAuthors."
    result, calls = run_review(monkeypatch, {"status": "revise", "findings": [issue]})
    assert result.status == "no_source" and not result.findings
    assert len(calls) == 1


@pytest.mark.parametrize("confirmation", [[False], []])
def test_review_never_publishes_semantically_unverified_findings(monkeypatch, confirmation):
    result, calls = run_review(
        monkeypatch, {"status": "revise", "findings": [finding()]}, confirmation,
        requirements=[{"title": "Authors", "description": "Store the author in Books.Author.", "weight": 100}],
    )
    assert result.status == "no_source" and not result.findings
    assert "Books.Author" in calls[1]["assignment_sections"]["requirement_1"]


def test_review_accepts_an_internal_gap_without_imposing_a_course_design(monkeypatch):
    result, _ = run_review(monkeypatch, {"status": "revise", "findings": [finding()]}, [True])
    assert result.status == "revise"
    assert result.finding_evidence[0].course is None
    assert result.source_ids == []


def test_review_can_decline_irrelevant_retrieved_material(monkeypatch):
    result, calls = run_review(monkeypatch, {"status": "no_source", "findings": []})
    assert result.status == "no_source" and not result.findings and len(calls) == 1


def test_review_accepts_structured_instructions_instead_of_description():
    request = ReviewRequest(title="Keys", context=context(), requirements=[
        {"title": "Explain a key", "description": "Use a relational example.", "weight": 100}
    ])
    assert request.description == ""
    with pytest.raises(ValidationError):
        ReviewRequest(title="Keys", description=" ", context=context())


@pytest.mark.parametrize(("extra", "saved_sections", "attachments", "expected"), [
    ("", {}, 0, True),
    ("Store an author name in each book record.", {}, 0, False),
    ("You can add tables as needed.", {}, 0, False),
    ("", {"requirement_1": "Record each book's writer in Authors."}, 0, False),
    ("", {"rubric_1": "Link books to author records."}, 0, False),
    ("", {}, 1, False),
])
def test_library_clarity_check_respects_other_saved_sections_and_design_choices(
    extra, saved_sections, attachments, expected,
):
    instructions = "1. Create Books, Members and Loans tables.\r\n   - List all books and their authors.\r\n" + extra
    result = _library_schema_gap({"description": instructions, **saved_sections}, attachments)
    if expected:
        assert result.assignment_quote == "List all books and their authors."
        assert "BookAuthors" not in result.issue
    else:
        assert result is None
