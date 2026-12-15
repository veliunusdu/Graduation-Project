# Week 12 integration demo

| Item | Demo data |
| --- | --- |
| Course | **Demo: Python Practice** |
| Student | An existing demo student at the same education level as the teacher |
| Course material | `positive-scores-notes.txt` |
| Assignment | **Sum Positive Scores** |
| Instructions | Write `sum_positive_scores(scores)` to add only strictly positive integers. Return 0 when no values qualify. |
| Submission | `positive-scores-submission.zip` |
| Teacher review | **80/100**. “Filter out negative scores before summing and test an empty list.” |

The submitted function deliberately sums the input without filtering. On `[5, -2, 0, 3]`, it returns 6 and the assignment expects 8. The intended finding points to line 2 of `solution.py`.

## Demonstration in Visual Studio

1. Start the web app. Sign in with the local demo teacher account from `Docs/AUTHENTICATION_SETUP.md`.
2. Create the demo course, keep it active, and enroll an existing demo student.
3. Open **Course materials**, upload the TXT file, and verify that it reaches **Ready**.
4. Open **Create assignment**, enter the demo title and instructions, select a future due date, and choose **Save assignment**.
5. Sign in as the enrolled student. Open the assignment, choose **Create submission**, upload the ZIP, and choose **Save submission**.
6. Switch to the teacher, open the submission, and choose **Start analysis**. Check the result and evidence locations when the analysis completes.
7. Open **Analytics** and filter to the demo course. A fresh run shows one submission and one completed analysis. **Common issues** shows any persisted findings.
8. Return to the submission, enter the teacher grade and feedback, and save. Open the submission again as the student to see the teacher's grade and feedback.

## Automated acceptance

Run from the solution directory.

```powershell
dotnet test .\HomeworkPlatform.sln --filter 'FullyQualifiedName~Week12DemoTests'
```

The default run uses deterministic HTTP responses for material processing and analysis. It exercises the ASP.NET routes, temporary SQLite database, file uploads, background queue, result storage, analytics UI/API, and teacher review. It verifies one demo finding, a private feedback draft and 50/100 suggestion, and that only the teacher's independently saved 80/100 grade and feedback reach the student.

To use the real Python service on the same computer, start a separate local instance with a fresh vector database after the team's `POST /api/v1/submission-analyses` endpoint and Ollama models are available. From the solution directory, in the AI service terminal:

```powershell
$env:VECTOR_DB_PATH = Join-Path ([IO.Path]::GetTempPath()) ("edupilot-week12-" + [guid]::NewGuid().ToString("N") + ".db")
& '.\ai-service\.venv\Scripts\python.exe' -m uvicorn api.main:app --app-dir '.\ai-service' --host 127.0.0.1 --port 8001
```

In a second terminal at the solution directory:

```powershell
$env:EDUPILOT_WEEK12_LIVE_AI_URL = 'http://127.0.0.1:8001/'
try {
    dotnet test .\HomeworkPlatform.sln --filter 'FullyQualifiedName~Week12DemoTests'
} finally {
    Remove-Item Env:EDUPILOT_WEEK12_LIVE_AI_URL
}
```

The live test requires a completed analysis, evidence at `solution.py:2`, a draft, and a suggested score below full credit for the incorrect submission. The student's page must remain pending until the teacher saves. Use the isolated vector database because its course IDs come from the test application's temporary SQLite database.
