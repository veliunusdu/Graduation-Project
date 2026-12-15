# Submission analysis in the teacher panel

Open a ZIP submission as its course teacher and choose **Start analysis**. The web app queues the request, shows Pending or Running while work is in progress, and shows Completed, Partial, or Failed after the service responds. A currently active analysis prevents a second concurrent request for the same submission. Changes to the submission invalidate results for the earlier version. Teacher grading remains a separate action.

To check the teacher's assignment instructions before evaluating a student submission, use the separate [Test with AI Agent workflow](ASSIGNMENT_REVIEW.md).

The worker posts the version 1.0.0 JSON request to `POST /api/v1/submission-analyses` on the configured Python AI service. The teacher panel uses the existing service URL and timeout. It requests Requirement, Code Review, Security, Judge and Feedback. The response must echo the request and submission IDs and report the outcome of each requested agent. The web app saves validated findings, the summary and the reported model versions with the run status. Evidence in the results database contains source paths and line ranges. Teacher grades remain separate.

The web adapter reads supported UTF-8 source files directly from the ZIP without extracting or executing them. It supplies at most 32 source files, up to 64 KiB per file and 256 KiB of total source content. Unsupported, generated, binary, and oversized entries are reported as omissions. The existing upload size and storage rules still apply.

Assignment data comes from the database. Week 9 rubric criteria are attached to an assignment-wide rubric requirement because the generator form does not associate each criterion with a specific requirement. Rubric weights are normalized to 100. Older assignments with only a description use the description as their requirement.

The Python route runs the existing five-agent pipeline without executing student code. A separate response step can add `feedback_draft` and `suggested_grade` to a completed analysis without making another model call. Drafts use suggestions linked to matching source quotes. The grade combines weighted requirement checks (met: full credit; partially met: half; not met: zero), and only reuses a requirement check when it matches the criterion. Incomplete source inventory, missing or unverifiable evidence, and custom criteria without matching assessments leave the grade unset. The teacher can still grade manually.

The web app stores suggestions on the analysis version. The teacher can copy them into empty fields and edit them; only **Save grade and feedback** publishes the teacher's review. Suggestions from a partial, failed, or older submission version are not offered. If the service is unavailable, the teacher sees Failed and can retry. The [Week 12 demo](../samples/week12-demo/README.md) includes both a controlled web test and an optional live acceptance test.

**Teacher → Analytics** and `GET /Teacher/AnalyticsData?courseId=<id>` use only the signed-in teacher’s courses. Omitting `courseId` includes all of those courses. Completed and partial counts use the latest run for each current submission version. Common issues count findings from those completed and partial runs, grouped by category and severity.
