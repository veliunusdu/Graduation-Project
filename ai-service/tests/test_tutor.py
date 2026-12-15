import pytest
from pydantic import ValidationError

from tutor.service import (
    TutorAssignmentContext,
    TutorError,
    TutorHistoryTurn,
    TutorRequest,
    TutorSource,
    answer,
)
from schemas.context import AgentContext


def request(question, sources=None, history=None):
    return TutorRequest(
        question=question,
        context=AgentContext(course_id=1, education_level="HighSchool", grade_level=9),
        sources=sources or [],
        history=history or [],
    )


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
        user_content = kwargs["json"]["messages"][1]["content"]
        assert "https://docs.python.org/3/library/csv.html" in user_content
        assert "Python CSV documentation" in user_content
        assert "tür=web" in user_content
        return Response()

    monkeypatch.setattr("tutor.service.requests.post", post)
    source = TutorSource(
        source_id="s1",
        text="DictReader maps CSV rows to dictionaries.",
        source_type="web",
        title="Python CSV documentation",
        url="https://docs.python.org/3/library/csv.html",
    )
    assert answer(request("What does DictReader do?", [source])).citations == ["s1"]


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


def test_history_is_optional_for_existing_api_clients(monkeypatch):
    class Response:
        def raise_for_status(self):
            pass

        def json(self):
            return {
                "done": True,
                "done_reason": "stop",
                "message": {
                    "content": '{"explanation":"Kısa açıklama.","next_step":"Örnek dene.","citations":["s1"]}'
                },
            }

    captured = {}

    def post(*args, **kwargs):
        captured.update(kwargs["json"])
        return Response()

    monkeypatch.setattr("tutor.service.requests.post", post)
    req = TutorRequest.model_validate(
        {
            "question": "Birincil anahtar nedir?",
            "context": {"course_id": 1, "education_level": "HighSchool", "grade_level": 10},
            "sources": [{"source_id": "s1", "text": "Birincil anahtar satırı tekil tanımlar."}],
        }
    )
    assert req.history == []
    resp = answer(req)
    assert resp.status == "answered"
    user_content = captured["messages"][1]["content"]
    assert "ÖNCEKİ KONUŞMA" not in user_content
    assert "Birincil anahtar nedir?" in user_content


def test_follow_up_sends_chronological_history_and_grounding_system_instruction(monkeypatch):
    captured = {}

    class Response:
        def raise_for_status(self):
            pass

        def json(self):
            return {
                "done": True,
                "done_reason": "stop",
                "message": {
                    "content": '{"explanation":"LEFT JOIN sol tablodaki tüm satırları korur.","next_step":"Küçük bir LEFT JOIN sorgusu yaz.","citations":["s1"]}'
                },
            }

    def post(*args, **kwargs):
        captured.update(kwargs["json"])
        return Response()

    monkeypatch.setattr("tutor.service.requests.post", post)
    history = [
        TutorHistoryTurn(
            question="SQL join türlerini anlat",
            answer="Başlıca türler INNER JOIN ve LEFT JOIN olarak özetlenebilir.",
        ),
        TutorHistoryTurn(
            question="İlkini kısa örnekler misin?",
            answer="INNER JOIN yalnız eşleşen satırları döndürür.",
        ),
    ]
    data = request(
        "İkinci türü örnekler misin?",
        sources=[TutorSource(source_id="s1", text="LEFT JOIN sol tablodaki tüm kayıtları ve eşleşen sağ kayıtları getirir.")],
        history=history,
    )

    result = answer(data)
    assert result.status == "answered"
    assert result.citations == ["s1"]
    assert captured["think"] is True
    system_prompt = captured["messages"][0]["content"]
    assert "history" in system_prompt
    assert "sources" in system_prompt
    assert "istediği sırayı" in system_prompt
    assert "önceki yanıtı tekrarlama" in system_prompt
    user_content = captured["messages"][1]["content"]
    first_turn_pos = user_content.index("Tur 1 Öğrenci: SQL join türlerini anlat")
    second_turn_pos = user_content.index("Tur 2 Öğrenci: İlkini kısa örnekler misin?")
    sources_pos = user_content.index("BU İSTEĞİN KAYNAKLARI (sources):")
    question_pos = user_content.index("ÖĞRENCİNİN GÜNCEL SORUSU:\nİkinci türü örnekler misin?")
    assert first_turn_pos < second_turn_pos < sources_pos < question_pos
    assert "Tur 1 Tutor: Başlıca türler INNER JOIN ve LEFT JOIN olarak özetlenebilir." in user_content
    assert "Tur 2 Tutor: INNER JOIN yalnız eşleşen satırları döndürür." in user_content


def test_citation_from_previous_turn_is_rejected_if_not_in_current_sources(monkeypatch):
    class Response:
        def raise_for_status(self):
            pass

        def json(self):
            return {
                "done": True,
                "done_reason": "stop",
                "message": {
                    "content": '{"explanation":"Önceki kaynağa göre...","next_step":"Tekrar dene.","citations":["s2"]}'
                },
            }

    monkeypatch.setattr("tutor.service.requests.post", lambda *args, **kwargs: Response())
    data = request(
        "İkinci yöntemi biraz daha açıklar mısın?",
        sources=[TutorSource(source_id="s1", text="Güncel tek kaynak.")],
        history=[TutorHistoryTurn(question="Yöntemler neler?", answer="s2 kaynağında ikinci yöntem geçer.")],
    )
    with pytest.raises(TutorError):
        answer(data)


def test_no_source_and_guidance_only_preserved_with_history(monkeypatch):
    monkeypatch.setattr(
        "tutor.service.requests.post",
        lambda *a, **k: (_ for _ in ()).throw(AssertionError("model called")),
    )
    history = [TutorHistoryTurn(question="SQL join türleri neler?", answer="INNER JOIN ve LEFT JOIN vardır.")]

    no_src = answer(request("İkinci türü örnekler misin?", sources=[], history=history))
    assert no_src.status == "no_source"
    assert no_src.citations == []

    guidance = answer(
        request(
            "Ödevimin tamamını yaz",
            sources=[TutorSource(source_id="s1", text="Ders notu")],
            history=history,
        )
    )
    assert guidance.status == "guidance_only"
    assert guidance.citations == []


def test_history_enforces_pair_limit_utf8_byte_budget_and_non_blank_fields():
    with pytest.raises(ValidationError):
        request(
            "Takip sorusu",
            history=[TutorHistoryTurn(question=f"Soru {i}", answer=f"Yanıt {i}") for i in range(4)],
        )

    # 'ş' is 2 bytes in UTF-8: 1501 chars = 3002 bytes > 3000 byte limit
    with pytest.raises(ValidationError):
        request(
            "Takip sorusu",
            history=[TutorHistoryTurn(question="a", answer="ş" * 1500)],
        )

    # Exactly 3000 UTF-8 bytes is accepted
    valid = request(
        "Takip sorusu",
        history=[TutorHistoryTurn(question="aa", answer="ş" * 1499)],
    )
    assert len(valid.history) == 1

    with pytest.raises(ValidationError):
        TutorHistoryTurn(question="   ", answer="Yanıt")

    with pytest.raises(ValidationError):
        TutorHistoryTurn(question="Soru", answer="Yanıt", extra_field="nope")
