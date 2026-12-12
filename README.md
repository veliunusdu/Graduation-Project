# EduPilot

EduPilot is an AI-assisted homework and learning platform. Teachers manage courses,
enroll students, publish assignments, and provide grades and feedback. Students
submit work and can ask the AI Tutor for guidance based on course materials.

The ASP.NET Core MVC application stores accounts, courses, assignments, and
submissions in SQLite. A separate FastAPI service processes documents, stores
embeddings in a SQLite index, and calls local Ollama models. Development defaults
are `web/App_Data/homework.db` and `ai-service/data/vector_store.db`.

## Web quickstart

Requires .NET SDK 8.0.425 or a compatible newer SDK selected by [global.json](global.json).
Run these commands in PowerShell from the repository root.

```powershell
dotnet restore HomeworkPlatform.sln
dotnet build HomeworkPlatform.sln --no-restore
$env:ASPNETCORE_ENVIRONMENT = 'Development'
$env:DOTNET_ENVIRONMENT = 'Development'
dotnet run --project web/HomeworkPlatform.Web.csproj --no-build --no-launch-profile --urls http://localhost:5080
```

Open [EduPilot](http://localhost:5080) and sign in with the demo accounts in
the [setup guide](KURULUM_VE_DEGISIKLIKLER.md). Database migrations apply at
startup. On the first Development startup, the application creates the demo
accounts, courses, and enrollments. Course, assignment, and manual grading
workflows can run with just the web application.

## Start the AI service

Start Ollama and install the models used for embeddings and Tutor responses.

```powershell
ollama pull bge-m3
ollama pull qwen3:1.7b
```

In a separate PowerShell terminal at the repository root, create the Python
environment and start FastAPI.

```powershell
python -m venv ai-service/.venv
& '.\ai-service\.venv\Scripts\python.exe' -m pip install -r ai-service/requirements.txt
& '.\ai-service\.venv\Scripts\python.exe' -m uvicorn api.main:app --app-dir '.\ai-service' --host 127.0.0.1 --port 8000
```

The [health endpoint](http://127.0.0.1:8000/health) checks that FastAPI is running.
Use `ollama list` to check that the models are available. The web application
uses `http://127.0.0.1:8000/` by default. If you choose another port, set
`AIService__BaseUrl` in the web terminal to the matching URL before starting the web application.
See the [Python setup guide](Docs/PYTHON_SERVICE_SETUP.md) for additional configuration.

### Optional Tavily web search

Copy [`ai-service/.env.example`](ai-service/.env.example) to `ai-service/.env`
if you do not already have a local file. Set these values with your own Tavily
API key and restart FastAPI.

```dotenv
WEB_SEARCH_PROVIDER=tavily
WEB_SEARCH_API_KEY=<your Tavily API key>
```

Keep the key in the Git-ignored `.env` file. The Tavily fallback sends the
search query to Tavily and uses Tavily credits. Leave the provider set to
`disabled` and keep the course's web search permission off for a local-only setup.

## Try course search and AI Tutor

1. Sign in as a teacher and open **Introduction to Programming → Course materials**.
   Upload [Programming_Loops_Functions.txt](Docs/SampleCourseMaterials/Programming_Loops_Functions.txt),
   select **Upload and process**, and wait for **Ready**.
2. Sign in as an enrolled student in a separate browser window. In the course's
   **Need help?** section, ask `How do I use a for loop to calculate the average of a list of scores?`.
   **Search sources** shows matching excerpts from that course. **Ask AI Tutor**
   generates guidance from eligible sources.
3. To try the fallbacks, edit the target course as its teacher. Both permissions
   are off by default. Enable the relevant permission and ask about a topic
   without a matching result in the earlier source tiers. With web search
   enabled, the Tutor also searches the web when a passage is found but does
   not cover the question.

AI Tutor checks course materials first, then shared materials when the course
has no matching passage. Web search stays off unless the teacher enables it.

| Source label | When Tutor uses it |
| --- | --- |
| **COURSE SOURCE** | A matching excerpt exists in a Ready material from the student's course. |
| **SHARED COURSE SOURCE** | Shared-material search is enabled in the target course, and a matching Ready material from another active course at the same education level and grade/year is explicitly shared. The student can see the excerpt without gaining download access. |
| **WEB SOURCE** | Web search is enabled in the target course, Tavily is configured, and either the earlier tiers have no eligible results or the Tutor judges those passages insufficient to answer the question. The source card shows the title, link, and retrieval date. |

On the teacher side, **Draft from course materials** prepares an editable
assignment draft. **Test with AI Agent** checks a saved assignment's wording
against course materials. Teachers review student submissions and enter grades
and feedback manually.

## Verify

```powershell
dotnet test HomeworkPlatform.sln
dotnet test HomeworkPlatform.sln -c Release
& '.\ai-service\.venv\Scripts\python.exe' -m pip install -r ai-service/requirements-dev.txt
Push-Location ai-service
try { & '.\.venv\Scripts\python.exe' -m pytest -q }
finally { Pop-Location }
```

[Project scope](Docs/PROJECT_SCOPE.md) and [collaboration conventions](CONTRIBUTING.md)
describe the roadmap and team workflow. See the [Week 1–2 completion report](Docs/WEEKS_1_2_COMPLETION.md)
and [manual agent verification](Docs/TestEvidence/Agents/2026-11-23/manual-e2e.md)
for development and test evidence.


## Ayşe - Week 3

Education levels, grade validation, active courses and the student enrolled-course screen are implemented. See [week 3 setup and verification](Docs/WEEK_3_AYSE.md).

## Veli - Week 3 verification

Course/enrollment checks use saved HighSchool/University fixture data. Debug and Release both passed 108/108 tests. See [Veli Week 3 review](Docs/VELI_WEEK3_AYSE_REVIEW_2026-10-13.md) for the 13-scenario matrix, TRX evidence and the open minor view-encoding finding.
