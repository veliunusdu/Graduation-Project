from fastapi.testclient import TestClient

from agents.chat import AgentError
from agents.submission_analysis import (
    _FeedbackOutput,
    _JudgeDecision,
    _RawEvidence,
    _RawFinding,
    _RawRequirementCheck,
    _RequirementAgentOutput,
    _SpecialistAgentOutput,
    analyze_submission,
)
from api.main import app
from schemas.submission_analysis import (
    AnalysisAssignmentContext,
    AnalysisRequirement,
    AnalysisRubricItem,
    AnalysisSourceFile,
    SubmissionAnalysisRequest,
)


def make_request() -> SubmissionAnalysisRequest:
    return SubmissionAnalysisRequest(
        contract_version="1.0.0",
        request_id="req-week12-001",
        submission_id=42,
        assignment=AnalysisAssignmentContext(
            assignment_id=10,
            course_id=1,
            title="Sum Positive Scores",
            description="Write sum_positive_scores(scores) to add only strictly positive integers. Return 0 when no values qualify.",
            education_level="HighSchool",
            grade_level=10,
            requirements=[
                AnalysisRequirement(
                    requirement_id="assignment-instructions",
                    title="Sum Positive Scores",
                    description="Add only strictly positive integers and return 0 when no values qualify.",
                )
            ],
            rubric=[
                AnalysisRubricItem(
                    rubric_id="rubric-instructions",
                    requirement_id="assignment-instructions",
                    criterion="Follows the assignment instructions",
                    weight=100.0,
                )
            ],
        ),
        requested_agents=["requirement", "code_review", "security", "judge", "feedback"],
        feedback_language="en",
        source_files=[
            AnalysisSourceFile(
                path="solution.py",
                content="def sum_positive_scores(scores):\n    return sum(scores)\n",
            )
        ],
    )


def test_full_five_agent_pipeline_merges_findings_and_extracts_real_evidence():
    calls = []

    def fake_complete(schema, system, user, **kwargs):
        calls.append(schema.__name__)
        if schema is _RequirementAgentOutput:
            return _RequirementAgentOutput(
                requirement_results=[
                    _RawRequirementCheck(
                        requirement_id="assignment-instructions",
                        status="not_met",
                        explanation="The function sums all numbers instead of filtering strictly positive values.",
                        evidence=[_RawEvidence(file_path="solution.py", line_start=2, line_end=2, excerpt="ignored")],
                    )
                ],
                findings=[
                    _RawFinding(
                        category="requirements",
                        severity="medium",
                        requirement_id="assignment-instructions",
                        title="Negative and zero scores are not filtered",
                        description="sum(scores) includes negative and zero inputs.",
                        suggestion="Filter the input list to strictly positive values before summing.",
                        evidence=[_RawEvidence(file_path="solution.py", line_start=2, line_end=2)],
                    )
                ],
            )
        if schema is _SpecialistAgentOutput and len(calls) == 2:
            return _SpecialistAgentOutput(
                findings=[
                    _RawFinding(
                        category="validation",
                        severity="high",
                        title="Missing positive-value filter",
                        description="Non-positive values are not excluded before calling sum.",
                        suggestion="Add a > 0 condition before summing.",
                        evidence=[_RawEvidence(file_path="solution.py", line_start=2, line_end=2)],
                    )
                ]
            )
        if schema is _SpecialistAgentOutput:
            return _SpecialistAgentOutput(findings=[])
        if schema is _JudgeDecision:
            return _JudgeDecision(
                keep_finding_ids=["req-1", "cr-1"],
                merged_groups=[["req-1", "cr-1"]],
            )
        if schema is _FeedbackOutput:
            return _FeedbackOutput(
                overall_summary="Filter out zero and negative scores before summing and test with mixed and empty lists."
            )
        raise AssertionError(f"Unexpected schema: {schema}")

    result = analyze_submission(make_request(), complete=fake_complete)

    assert result.contract_version == "1.0.0"
    assert result.request_id == "req-week12-001"
    assert result.submission_id == 42
    assert result.status == "completed"
    assert [(r.agent_type, r.status) for r in result.agent_runs] == [
        ("requirement", "completed"),
        ("code_review", "completed"),
        ("security", "completed"),
        ("judge", "completed"),
        ("feedback", "completed"),
    ]
    assert len(result.findings) == 1
    finding = result.findings[0]
    assert finding.agent_type == "judge"
    assert finding.severity == "high"
    assert finding.status == "needs_review"
    assert finding.contributing_agents == ["requirement", "code_review"]
    assert finding.evidence[0].file_path == "solution.py"
    assert finding.evidence[0].line_start == 2
    assert finding.evidence[0].line_end == 2
    assert finding.evidence[0].excerpt == "return sum(scores)"
    assert result.requirement_results[0].finding_ids == ["req-1"]
    assert "Filter out zero and negative scores" in (result.overall_summary or "")


def test_partial_status_skips_judge_and_feedback_when_one_analysis_agent_fails():
    call_count = 0

    def fake_complete(schema, system, user, **kwargs):
        nonlocal call_count
        call_count += 1
        if schema is _RequirementAgentOutput:
            return _RequirementAgentOutput(
                requirement_results=[
                    _RawRequirementCheck(
                        requirement_id="assignment-instructions",
                        status="not_met",
                        explanation="Missing filter.",
                        evidence=[_RawEvidence(file_path="solution.py", line_start=2, line_end=2)],
                    )
                ],
                findings=[
                    _RawFinding(
                        category="requirements",
                        severity="medium",
                        requirement_id="assignment-instructions",
                        title="Missing filter",
                        description="Adds negative values.",
                        suggestion="Filter values > 0.",
                        evidence=[_RawEvidence(file_path="solution.py", line_start=2, line_end=2)],
                    )
                ],
            )
        if call_count == 2:
            return _SpecialistAgentOutput(findings=[])
        raise AgentError("Security agent timed out")

    result = analyze_submission(make_request(), complete=fake_complete)
    assert result.status == "partial"
    assert [(r.agent_type, r.status) for r in result.agent_runs] == [
        ("requirement", "completed"),
        ("code_review", "completed"),
        ("security", "failed"),
        ("judge", "skipped"),
        ("feedback", "skipped"),
    ]
    assert len(result.findings) == 1
    assert result.overall_summary is None


def test_failed_status_returns_empty_findings_when_all_analysis_agents_fail():
    def always_fail(schema, system, user, **kwargs):
        raise AgentError("Ollama down")

    result = analyze_submission(make_request(), complete=always_fail)
    assert result.status == "failed"
    assert result.findings == []
    assert result.requirement_results == []
    assert result.overall_summary is None
    assert [(r.agent_type, r.status) for r in result.agent_runs] == [
        ("requirement", "failed"),
        ("code_review", "failed"),
        ("security", "failed"),
        ("judge", "skipped"),
        ("feedback", "skipped"),
    ]


def test_invalid_evidence_is_sanitized_and_non_requirement_findings_without_evidence_are_dropped():
    call_index = 0

    def fake_complete(schema, system, user, **kwargs):
        nonlocal call_index
        call_index += 1
        if schema is _RequirementAgentOutput:
            return _RequirementAgentOutput(requirement_results=[], findings=[])
        if call_index == 2:
            return _SpecialistAgentOutput(
                findings=[
                    _RawFinding(
                        category="invalid_cat",
                        severity="low",
                        title="Ghost file issue",
                        description="Claims an issue in a non-existent file.",
                        suggestion="Fix it.",
                        evidence=[_RawEvidence(file_path="does_not_exist.py", line_start=99, line_end=100)],
                    )
                ]
            )
        if call_index == 3:
            return _SpecialistAgentOutput(findings=[])
        if schema is _FeedbackOutput:
            return _FeedbackOutput(overall_summary="No verified issues found.")
        raise AssertionError(f"Unexpected call {schema}")

    result = analyze_submission(make_request(), complete=fake_complete)
    assert result.status == "completed"
    assert result.findings == []
    assert len(result.requirement_results) == 1


def test_fastapi_exposes_submission_analyses_route(monkeypatch):
    def fake_analyze(req):
        return analyze_submission(
            req,
            complete=lambda schema, *a, **k: (
                _RequirementAgentOutput(requirement_results=[], findings=[])
                if schema is _RequirementAgentOutput
                else _SpecialistAgentOutput(findings=[])
                if schema is _SpecialistAgentOutput
                else _FeedbackOutput(overall_summary="Done.")
            ),
        )

    monkeypatch.setattr("api.main.analyze_submission", fake_analyze)
    client = TestClient(app)
    openapi = client.get("/openapi.json").json()
    assert "/api/v1/submission-analyses" in openapi["paths"]

    resp = client.post("/api/v1/submission-analyses", json=make_request().model_dump())
    assert resp.status_code == 200
    body = resp.json()
    assert body["status"] == "completed"
    assert body["request_id"] == "req-week12-001"
