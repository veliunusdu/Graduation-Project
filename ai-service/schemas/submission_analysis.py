from typing import Literal

from pydantic import BaseModel, ConfigDict, Field, StrictInt, model_validator

CONTRACT_VERSION = "1.0.0"

AnalysisAgentType = Literal["requirement", "code_review", "security"]
AgentType = Literal["requirement", "code_review", "security", "judge", "feedback"]
FindingAgentType = Literal["requirement", "code_review", "security", "judge"]
AgentRunStatus = Literal["completed", "failed", "skipped"]
AnalysisOverallStatus = Literal["completed", "partial", "failed"]
FindingSeverity = Literal["info", "low", "medium", "high"]
RequirementStatus = Literal["met", "partially_met", "not_met", "not_verifiable"]

ALLOWED_CATEGORIES: tuple[str, ...] = (
    "requirements",
    "architecture",
    "readability",
    "separation_of_concerns",
    "duplication",
    "error_handling",
    "validation",
    "database_usage",
    "authentication_authorization",
    "file_handling",
    "credentials",
    "sql_injection",
    "sensitive_data_exposure",
    "other",
)

FindingCategory = Literal[
    "requirements",
    "architecture",
    "readability",
    "separation_of_concerns",
    "duplication",
    "error_handling",
    "validation",
    "database_usage",
    "authentication_authorization",
    "file_handling",
    "credentials",
    "sql_injection",
    "sensitive_data_exposure",
    "other",
]


class AnalysisRequirement(BaseModel):
    model_config = ConfigDict(extra="forbid")
    requirement_id: str = Field(min_length=1, max_length=100)
    title: str = Field(min_length=1, max_length=200)
    description: str = Field(min_length=1, max_length=4000)


class AnalysisRubricItem(BaseModel):
    model_config = ConfigDict(extra="forbid")
    rubric_id: str = Field(min_length=1, max_length=100)
    requirement_id: str = Field(min_length=1, max_length=100)
    criterion: str = Field(min_length=1, max_length=1000)
    weight: float = Field(ge=0, le=100)


class AnalysisAssignmentContext(BaseModel):
    model_config = ConfigDict(extra="forbid")
    assignment_id: StrictInt = Field(gt=0)
    course_id: StrictInt = Field(gt=0)
    title: str = Field(min_length=1, max_length=200)
    description: str = Field(min_length=1, max_length=10000)
    education_level: Literal["HighSchool", "University"]
    grade_level: StrictInt
    requirements: list[AnalysisRequirement] = Field(min_length=1, max_length=50)
    rubric: list[AnalysisRubricItem] = Field(default_factory=list, max_length=50)


class AnalysisSourceFile(BaseModel):
    model_config = ConfigDict(extra="forbid")
    path: str = Field(min_length=1, max_length=240)
    content: str = Field(min_length=1, max_length=65536)


class AnalysisOmission(BaseModel):
    model_config = ConfigDict(extra="forbid")
    path: str = Field(min_length=1, max_length=240)
    reason: str = Field(min_length=1, max_length=100)


class AnalysisManifest(BaseModel):
    model_config = ConfigDict(extra="forbid")
    inventory_complete: bool = True
    omitted_files: list[AnalysisOmission] = Field(default_factory=list, max_length=500)


class SubmissionAnalysisRequest(BaseModel):
    model_config = ConfigDict(extra="forbid")
    contract_version: Literal["1.0.0"] = CONTRACT_VERSION
    request_id: str = Field(min_length=1, max_length=100)
    submission_id: StrictInt = Field(gt=0)
    assignment: AnalysisAssignmentContext
    requested_agents: list[AgentType] = Field(min_length=1, max_length=5)
    feedback_language: str = Field(default="en", min_length=2, max_length=20)
    source_files: list[AnalysisSourceFile] = Field(min_length=1, max_length=32)
    source_manifest: AnalysisManifest = Field(default_factory=AnalysisManifest)

    @model_validator(mode="after")
    def validate_unique_agents_and_files(self):
        if len(set(self.requested_agents)) != len(self.requested_agents):
            raise ValueError("requested_agents must not contain duplicates.")
        if len({f.path for f in self.source_files}) != len(self.source_files):
            raise ValueError("source_files paths must be unique.")
        return self


class AgentRunResult(BaseModel):
    model_config = ConfigDict(extra="forbid")
    agent_type: AgentType
    status: AgentRunStatus


class FindingEvidence(BaseModel):
    model_config = ConfigDict(extra="forbid")
    file_path: str = Field(min_length=1, max_length=240)
    line_start: int | None = Field(default=None, ge=1)
    line_end: int | None = Field(default=None, ge=1)
    excerpt: str = Field(min_length=1, max_length=1000)


class RequirementCheckResult(BaseModel):
    model_config = ConfigDict(extra="forbid")
    requirement_id: str = Field(min_length=1, max_length=100)
    status: RequirementStatus
    explanation: str = Field(min_length=1, max_length=4000)
    evidence: list[FindingEvidence] = Field(default_factory=list, max_length=16)
    finding_ids: list[str] = Field(default_factory=list, max_length=50)


class AnalysisFinding(BaseModel):
    model_config = ConfigDict(extra="forbid")
    finding_id: str = Field(min_length=1, max_length=100)
    agent_type: FindingAgentType
    category: FindingCategory
    severity: FindingSeverity
    status: Literal["needs_review"] = "needs_review"
    requirement_id: str | None = Field(default=None, max_length=100)
    title: str = Field(min_length=1, max_length=200)
    description: str = Field(min_length=1, max_length=6000)
    evidence: list[FindingEvidence] = Field(default_factory=list, max_length=16)
    suggestion: str = Field(min_length=1, max_length=4000)
    contributing_agents: list[AnalysisAgentType] = Field(min_length=1, max_length=3)


class ModelIdentity(BaseModel):
    model_config = ConfigDict(extra="forbid")
    name: str = Field(min_length=1, max_length=120)
    digest: str | None = Field(default=None, max_length=150)


class AnalysisMetadata(BaseModel):
    model_config = ConfigDict(extra="forbid")
    model_versions: list[ModelIdentity] = Field(default_factory=list, max_length=10)


class SubmissionAnalysisResponse(BaseModel):
    model_config = ConfigDict(extra="forbid")
    contract_version: Literal["1.0.0"] = CONTRACT_VERSION
    request_id: str
    analysis_id: str
    submission_id: int
    status: AnalysisOverallStatus
    agent_runs: list[AgentRunResult]
    requirement_results: list[RequirementCheckResult]
    findings: list[AnalysisFinding]
    overall_summary: str | None = None
    feedback_draft: str | None = Field(default=None, max_length=4500)
    suggested_grade: StrictInt | None = Field(default=None, ge=0, le=100)
    metadata: AnalysisMetadata = Field(default_factory=AnalysisMetadata)
