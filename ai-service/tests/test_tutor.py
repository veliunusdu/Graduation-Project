import pytest
from pydantic import ValidationError

from tutor.service import (
    TutorAssignmentContext,
    TutorError,
    TutorHistoryMessage,
    TutorRequest,
    TutorSource,
    answer,
)
from schemas.context import AgentContext


def request(question, sources=None):
    return TutorRequest(question=question, context=AgentContext(course_id=1, education_level="HighSchool", grade_level=9), sources=sources or [])


def test_no_sources_never_calls_model(monkeypatch):
    monkeypatch.setattr("tutor.service.requests.post", lambda *a, **k: (_ for _ in ()).throw(AssertionError("model called")))
    result = answer(request("Bu dersin not politikası nedir?"))
    assert result.status == "no_source" and not result.citations


def test_web_source_url_is_serialized_for_the_model(monkeypatch):
    class Response:
        def raise_for_status(self):
            pass

        def json(self):
            return {
                "done": True,
                "done_reason": "stop",
                "message": {
                    "content": '{"explanation":"Read the example.","next_step":"Try it.","citations":["s1"]}'
                },
            }

    def post(*args, **kwargs):
        assert kwargs["json"]["think"] is True
        user_content = kwargs["json"]["messages"][1]["content"]
        assert "https://docs.python.org/3/library/csv.html" in user_content
        assert "Python CSV documentation" in user_content
        assert "tür=web" in user_content
        assert "Tur 1 Öğrenci: How are CSV rows represented?" in user_content
        assert "Tur 1 Tutor: A parser can read them as dictionaries." in user_content
        return Response()

    monkeypatch.setattr("tutor.service.requests.post", post)
    source = TutorSource(
        source_id="s1",
        text="DictReader maps CSV rows to dictionaries.",
        source_type="web",
        title="Python CSV documentation",
        url="https://docs.python.org/3/library/csv.html",
    )
    data = request("What does DictReader do?", [source])
    data.conversation_history = [
        TutorHistoryMessage(role="user", content="How are CSV rows represented?"),
        TutorHistoryMessage(role="assistant", content="A parser can read them as dictionaries."),
    ]
    assert answer(data).citations == ["s1"]


def test_explicit_full_assignment_never_calls_model(monkeypatch):
    monkeypatch.setattr("tutor.service.requests.post", lambda *a, **k: (_ for _ in ()).throw(AssertionError("model called")))
    result = answer(request("Ödevimin tamamını yaz", [TutorSource(source_id="s1", text="Ders notu")]))
    assert result.status == "guidance_only"


@pytest.mark.parametrize("done_reason,content,should_fail", [
    ("stop", '{"explanation":"Açıklama","next_step":"Dene","citations":["s1"]}', False),
    ("length", '{"explanation":"Açıklama","next_step":"Dene","citations":["s1"]}', True),
    ("stop", '{"explanation":"Açıklama","next_step":"Dene","citations":["invented"]}', True),
    ("stop", 'invalid JSON', True),
])
def test_generated_answer_requires_complete_valid_source_references(monkeypatch, done_reason, content, should_fail):
    class Response:
        def raise_for_status(self):
            pass
        def json(self):
            return {"done": True, "done_reason": done_reason, "message": {"content": content}}
    monkeypatch.setattr("tutor.service.requests.post", lambda *a, **k: Response())
    data = request("Bölme nasıl çalışır?", [TutorSource(source_id="s1", text="Ders notu")])
    if should_fail:
        with pytest.raises(TutorError):
            answer(data)
    else:
        assert answer(data).citations == ["s1"]


def test_assignment_context_is_included_in_grounded_model_prompt(monkeypatch):
    captured = {}

    class Response:
        def raise_for_status(self):
            pass

        def json(self):
            return {
                "done": True,
                "done_reason": "stop",
                "message": {
                    "content": '{"explanation":"Açıklama","next_step":"Dene","citations":["s1"]}'
                },
            }

    def post(*args, **kwargs):
        captured.update(kwargs["json"])
        return Response()

    monkeypatch.setattr("tutor.service.requests.post", post)
    data = TutorRequest(
        question="Bu ödeve nasıl başlamalıyım?",
        context=AgentContext(course_id=1, education_level="University", grade_level=2),
        sources=[TutorSource(source_id="s1", text="Döngüler ve fonksiyonlar ders notu")],
        assignment=TutorAssignmentContext(
            assignment_id=7,
            title="Öğrenci notlarını işleme",
            description="Ortalama ve geçen öğrenci sayısını hesapla.",
        ),
    )

    assert answer(data).citations == ["s1"]
    user_content = captured["messages"][1]["content"]
    assert "Bu ödeve nasıl başlamalıyım?" in user_content
    assert "ID: 7" in user_content
    assert "Başlık: Öğrenci notlarını işleme" in user_content
    assert "Açıklama: Ortalama ve geçen öğrenci sayısını hesapla." in user_content


def test_assignment_help_falls_back_to_safe_grounded_guidance_for_invalid_model_output(monkeypatch):
    class Response:
        def raise_for_status(self):
            pass

        def json(self):
            return {
                "done": True,
                "done_reason": "stop",
                "message": {
                    "content": '{"explanation":"Açıklama","next_step":"Dene","citations":["invented"]}'
                },
            }

    monkeypatch.setattr("tutor.service.requests.post", lambda *args, **kwargs: Response())
    data = TutorRequest(
        question="Bu ödeve yardım et",
        context=AgentContext(course_id=1, education_level="University", grade_level=2),
        sources=[TutorSource(source_id="s1", text="Döngüler ve fonksiyonlar ders notu")],
        assignment=TutorAssignmentContext(
            assignment_id=7,
            title="Öğrenci notlarını işleme",
            description="Ortalama hesapla.",
        ),
    )

    result = answer(data)
    assert result.status == "answered"
    assert result.citations == ["s1"]
    assert "Öğrenci notlarını işleme" in result.explanation
    assert "Tam çözümü" in result.explanation


def test_follow_up_sends_chronological_conversation_history_and_grounding_rules(monkeypatch):
    captured = {}

    class Response:
        def raise_for_status(self):
            pass

        def json(self):
            return {
                "done": True,
                "done_reason": "stop",
                "message": {
                    "content": '{"explanation":"LEFT JOIN sol tablodaki tüm satırları döndürür.","next_step":"Küçük bir sorgu dene.","citations":["s1"]}'
                },
            }

    def post(*args, **kwargs):
        captured.update(kwargs["json"])
        return Response()

    monkeypatch.setattr("tutor.service.requests.post", post)
    data = request(
        "Bahsettiğin ikinci yöntemi örnekle açıklar mısın?",
        sources=[TutorSource(source_id="s1", text="LEFT JOIN sol tablonun tüm satırlarını döndürür.")],
    )
    data.conversation_history = [
        TutorHistoryMessage(role="user", content="Önce RIGHT JOIN, sonra LEFT JOIN anlat."),
        TutorHistoryMessage(role="assistant", content="1. RIGHT JOIN sağ tabloyu, 2. LEFT JOIN sol tabloyu döndürür."),
    ]

    result = answer(data)
    assert result.status == "answered"
    assert result.citations == ["s1"]
    assert captured["think"] is True
    system_prompt = captured["messages"][0]["content"]
    assert "conversation_history" in system_prompt
    assert "sources" in system_prompt
    assert "istediği sırayı" in system_prompt
    assert "önceki yanıtı tekrarlama" in system_prompt
    user_content = captured["messages"][1]["content"]
    turn_pos = user_content.index("Tur 1 Öğrenci: Önce RIGHT JOIN, sonra LEFT JOIN anlat.")
    sources_pos = user_content.index("BU İSTEĞİN KAYNAKLARI (sources):")
    question_pos = user_content.index("ÖĞRENCİNİN GÜNCEL SORUSU:\nBahsettiğin ikinci yöntemi örnekle açıklar mısın?")
    assert turn_pos < sources_pos < question_pos


def test_blank_history_message_is_rejected():
    with pytest.raises(ValidationError):
        TutorHistoryMessage(role="user", content="   ")
