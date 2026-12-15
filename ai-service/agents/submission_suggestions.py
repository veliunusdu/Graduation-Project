from decimal import ROUND_HALF_UP, Decimal

from schemas.submission_analysis import (
    FindingEvidence,
    SubmissionAnalysisRequest,
    SubmissionAnalysisResponse,
)

_CREDIT = {"met": Decimal(1), "partially_met": Decimal("0.5"), "not_met": Decimal(0)}
_FULL_WEIGHT = Decimal(100)


def _verified_evidence(evidence: list[FindingEvidence], lines_by_path: dict[str, list[str]]) -> bool:
    for location in evidence:
        lines = lines_by_path.get(location.file_path)
        start, end = location.line_start, location.line_end
        quote = location.excerpt.strip()
        if lines and start is not None and end is not None and 1 <= start <= end <= len(lines) and quote:
            if quote in "\n".join(lines[start - 1:end]).strip():
                return True
    return False


def _normalized(text: str) -> str:
    return " ".join(text.casefold().split())


def _score(
    request: SubmissionAnalysisRequest,
    result: SubmissionAnalysisResponse,
    lines_by_path: dict[str, list[str]],
) -> int | None:
    manifest = request.source_manifest
    if not manifest.inventory_complete or manifest.omitted_files:
        return None

    requirements = {item.requirement_id: item for item in request.assignment.requirements}
    checks = {item.requirement_id: item for item in result.requirement_results}
    if (len(requirements) != len(request.assignment.requirements)
        or len(checks) != len(result.requirement_results)
        or set(requirements) != set(checks)):
        return None
    if any(check.status not in _CREDIT or not _verified_evidence(check.evidence, lines_by_path)
           for check in checks.values()):
        return None
    grounded_issues = {
        finding.requirement_id for finding in result.findings
        if finding.category == "requirements" and _verified_evidence(finding.evidence, lines_by_path)
    }
    if any((check.status == "met" and key in grounded_issues)
           or (check.status == "not_met" and key not in grounded_issues)
           for key, check in checks.items()):
        return None

    rubric = request.assignment.rubric
    if not rubric or len({item.rubric_id for item in rubric}) != len(rubric):
        return None
    weights = [Decimal(str(item.weight)) for item in rubric]
    total = sum(weights)
    if any(weight <= 0 for weight in weights) or abs(total - _FULL_WEIGHT) > Decimal("0.01"):
        return None

    credit = Decimal(0)
    for criterion, weight in zip(rubric, weights, strict=True):
        requirement = requirements.get(criterion.requirement_id)
        if requirement is None:
            return None
        criterion_text = _normalized(criterion.criterion)
        # The existing pipeline reports requirement results, not criterion results.
        # Only reuse a check when the criterion actually describes that requirement.
        if criterion_text not in {_normalized(requirement.title), _normalized(requirement.description)}:
            if not (len(rubric) == len(requirements) == 1
                    and criterion.rubric_id == "rubric-instructions"
                    and criterion.requirement_id == "assignment-instructions"
                    and criterion_text == "follows the assignment instructions"):
                return None
        credit += weight * _CREDIT[checks[criterion.requirement_id].status]
    return int((_FULL_WEIGHT * credit / total).quantize(Decimal(1), rounding=ROUND_HALF_UP))


def with_teacher_suggestions(
    request: SubmissionAnalysisRequest,
    result: SubmissionAnalysisResponse,
) -> SubmissionAnalysisResponse:
    """Derive optional teacher-only suggestions without calling or replacing any analysis agent."""
    completed = {run.agent_type for run in result.agent_runs if run.status == "completed"}
    if result.status != "completed" or "feedback" not in completed:
        return result

    lines_by_path = {source.path: source.content.split("\n") for source in request.source_files}
    grade = _score(request, result, lines_by_path) if "requirement" in completed else None
    actions = list(dict.fromkeys(
        " ".join(finding.suggestion.split())
        for finding in result.findings
        if finding.suggestion.strip() and _verified_evidence(finding.evidence, lines_by_path)
    ))[:5]
    turkish = request.feedback_language.casefold().startswith("tr")
    draft = None
    if actions:
        intro = ("Teslimini aşağıdaki önerilerle gözden geçir:"
                 if turkish else "Review your submission using the following suggestions:")
        draft = "\n\n".join([intro, *(f"- {action}" for action in actions)])[:4500].rstrip()
    elif grade == 100 and not result.findings:
        draft = ("İncelenen kod, doğrulanabilen rubrik ölçütlerini karşılıyor."
                 if turkish else "The reviewed source meets the verified rubric criteria.")
    return result.model_copy(update={"feedback_draft": draft, "suggested_grade": grade})
