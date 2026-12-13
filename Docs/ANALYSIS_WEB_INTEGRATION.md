# Submission analysis in the teacher panel

Open a ZIP submission as its course teacher and choose **Start analysis**. The web app queues the request, shows Pending or Running while work is in progress, and shows Completed, Partial, or Failed after the service responds. A currently active analysis prevents a second concurrent request for the same submission. Changes to the submission invalidate results for the earlier version. Teacher grading remains a separate action.

The worker posts the version 1.0.0 JSON request to `POST /api/v1/submission-analyses` on the configured Python AI service. The teacher panel uses the existing service URL and timeout. It requests Requirement, Code Review and Security analysis. The response must echo the request and submission IDs and report the outcome of each requested agent. Findings and grades are outside the Week 10 web persistence scope.

The web adapter reads supported UTF-8 source files directly from the ZIP without extracting or executing them. It supplies at most 32 source files, up to 64 KiB per file and 256 KiB of total source content. Unsupported, generated, binary, and oversized entries are reported as omissions. The existing upload size and storage rules still apply.

Assignment data comes from the database. Week 9 rubric criteria are attached to an assignment-wide rubric requirement because the generator form does not associate each criterion with a specific requirement. Rubric weights are normalized to 100. Older assignments with only a description use the description as their requirement.

The Python route and agent pipeline are separate team deliverables. If the route is unavailable, the teacher sees Failed with an explanation and can retry after the service is ready. The web integration tests use a controlled HTTP response to verify the contract and status transitions.
