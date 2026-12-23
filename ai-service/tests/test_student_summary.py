import json

import pytest
from fastapi.testclient import TestClient

from api.main import app

FACTS = {
    "average": 62.5, "class_average": 74.2, "latest_grade": 55, "earlier_average": 70.0,
    "assigned": 4, "submitted": 3, "late": 1, "overdue_missing": 1,
    "assignments": [{"title": "Loops", "status": "graded", "grade": 55, "class_average": 71.0, "earlier_grades": [40]}],
    "criteria": [{"name": "Testing", "percent": 40.0, "class_percent": 68.0}],
    "strengths": [], "weaknesses": ["Error handling and validation"], "recurring_issues": ["validation"],
}


def reply_with(monkeypatch, content, captured=None):
    class Response:
        def raise_for_status(self):
            pass

        def json(self):
            return {"done": True, "done_reason": "stop", "message": {"content": json.dumps(content)}}

    def post(url, json, timeout):
        if captured is not None:
            captured.update(json)
        return Response()

    monkeypatch.setattr("agents.chat.requests.post", post)


def test_summary_keeps_supported_sentences_and_adds_the_suggestion(monkeypatch):
    captured = {}
    reply_with(monkeypatch, {
        "sentences": ["The student averages 62.5, below the class average of 74.2.", "They scored 12 on Loops.",
                      "Their Loops grade rose from 40 to 55."],
        "suggestion": "Review testing together.",
    }, captured)
    response = TestClient(app).post("/students/summary", json=FACTS)
    assert response.status_code == 200
    assert response.json()["summary"] == (
        "The student averages 62.5, below the class average of 74.2. Their Loops grade rose from 40 to 55."
        "\n\nSuggestion: Review testing together."
    )
    assert json.loads(captured["messages"][1]["content"])["criteria"][0]["name"] == "Testing"


@pytest.mark.parametrize("content", [
    {"sentences": ["Average 99.", "Grade 98.", "The student is doing well."], "suggestion": "Continue."},
    {"sentences": ["One sentence."], "suggestion": "Continue."},
    {"unexpected": True},
])
def test_unusable_model_output_is_reported_as_unavailable(monkeypatch, content):
    reply_with(monkeypatch, content)
    assert TestClient(app).post("/students/summary", json=FACTS).status_code == 502


def test_identity_fields_are_rejected():
    assert TestClient(app).post("/students/summary", json={**FACTS, "name": "Someone"}).status_code == 422
