import pytest
from fastapi.testclient import TestClient

from agents.submission_suggestions import with_teacher_suggestions
from api.main import app
from schemas.submission_analysis import (
    AnalysisFinding,
    AnalysisManifest,
    AnalysisRubricItem,
    FindingEvidence,
    RequirementCheckResult,
    SubmissionAnalysisRequest,
    SubmissionAnalysisResponse,
)
from test_submission_analysis import make_request

_PATH = "solution.py"
_LINE = "return sum(scores)"
_ACTION = "Exclude non-positive scores before summing."


def _result(request, *, assessments=("partially_met",), evidence=None, status="completed", findings=True):
    evidence = [FindingEvidence(file_path=_PATH, line_start=2, line_end=2, excerpt=_LINE)] if evidence is None else evidence
    return SubmissionAnalysisResponse(
        contract_version=request.contract_version,
        request_id=request.request_id,
        analysis_id="test-analysis",
        submission_id=request.submission_id,
        status=status,
        agent_runs=[{"agent_type": agent, "status": "completed"} for agent in request.requested_agents],
        requirement_results=[
            RequirementCheckResult(requirement_id=req.requirement_id, status=assessment,
                                   explanation="Assessment from source.", evidence=evidence)
            for req, assessment in zip(request.assignment.requirements, assessments, strict=True)
        ],
        findings=[AnalysisFinding(finding_id="issue", agent_type="requirement", category="requirements",
                                  requirement_id=request.assignment.requirements[0].requirement_id,
                                  severity="medium", title="Non-positive scores are included",
                                  description="The code sums every input.", evidence=evidence,
                                  suggestion=_ACTION, contributing_agents=["requirement"])] if findings else [],
        overall_summary="Keep the existing pipeline summary unchanged.",
    )


@pytest.mark.parametrize(("assessment", "expected"), [("met", 100), ("partially_met", 50), ("not_met", 0)])
def test_suggests_credit_from_an_evidenced_requirement(assessment, expected):
    request = make_request()
    result = _result(request, assessments=(assessment,), findings=assessment != "met")
    output = with_teacher_suggestions(request, result)

    assert output.suggested_grade == expected
    assert output.feedback_draft
    assert output.overall_summary == result.overall_summary
    assert output.agent_runs == result.agent_runs
    assert result.suggested_grade is None


def test_weighted_rubric_can_reuse_two_explicit_requirement_assessments():
    request = make_request()
    req = request.assignment.requirements[0]
    request.assignment.requirements.append(req.model_copy(update={"requirement_id": "empty", "title": "Handle empty input"}))
    request.assignment.rubric = [
        AnalysisRubricItem(rubric_id="sum", requirement_id=req.requirement_id, criterion=req.title, weight=70),
        AnalysisRubricItem(rubric_id="empty", requirement_id="empty", criterion="Handle empty input", weight=30),
    ]
    output = with_teacher_suggestions(request, _result(request, assessments=("partially_met", "met")))
    assert output.suggested_grade == 65


@pytest.mark.parametrize(("assessment", "findings"), [("met", True), ("not_met", False)])
def test_score_is_withheld_when_requirement_status_disagrees_with_findings(assessment, findings):
    request = make_request()
    result = _result(request, assessments=(assessment,), findings=findings)
    assert with_teacher_suggestions(request, result).suggested_grade is None


@pytest.mark.parametrize(("line", "quote"), [(None, _LINE), (2, "fabricated quote"), (1, _LINE), (9, _LINE)])
def test_unverified_line_or_quote_cannot_drive_a_feedback_draft_or_grade(line, quote):
    request = make_request()
    result = _result(request, evidence=[FindingEvidence(file_path=_PATH, line_start=line, line_end=line, excerpt=quote)])
    output = with_teacher_suggestions(request, result)
    assert output.feedback_draft is None
    assert output.suggested_grade is None


@pytest.mark.parametrize("reason", ["incomplete", "omitted", "custom", "unverifiable", "weights", "duplicate"])
def test_grade_is_withheld_when_not_all_rubric_criteria_are_supported(reason):
    request = make_request()
    result = _result(request)
    if reason == "incomplete":
        request.source_manifest = AnalysisManifest(inventory_complete=False)
    elif reason == "omitted":
        request.source_manifest = AnalysisManifest(omitted_files=[{"path": "notes.pdf", "reason": "unsupported_type"}])
    elif reason == "custom":
        request.assignment.rubric[0].criterion = "Clarity: meaningful names and comments"
    elif reason == "unverifiable":
        result.requirement_results[0].status = "not_verifiable"
    elif reason == "weights":
        request.assignment.rubric[0].weight = 90
    elif reason == "duplicate":
        result.requirement_results.append(result.requirement_results[0])

    output = with_teacher_suggestions(request, result)
    assert output.suggested_grade is None
    assert _ACTION in output.feedback_draft


@pytest.mark.parametrize("status", ["partial", "failed", "feedback_skipped"])
def test_incomplete_pipeline_never_creates_teacher_suggestions(status):
    request = make_request()
    result = _result(request)
    if status == "feedback_skipped":
        result.agent_runs[-1].status = "skipped"
    else:
        result.status = status
    output = with_teacher_suggestions(request, result)
    assert output.suggested_grade is None
    assert output.feedback_draft is None


def test_fastapi_adds_suggestions_to_the_existing_response_contract(monkeypatch):
    def fake_analyze(request: SubmissionAnalysisRequest) -> SubmissionAnalysisResponse:
        return _result(request)

    monkeypatch.setattr("api.main.analyze_submission", fake_analyze)
    response = TestClient(app).post("/api/v1/submission-analyses", json=make_request().model_dump())

    assert response.status_code == 200
    payload = response.json()
    assert payload["contract_version"] == "1.0.0"
    assert payload["suggested_grade"] == 50
    assert _ACTION in payload["feedback_draft"]
