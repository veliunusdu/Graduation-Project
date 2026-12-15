# Test with AI Agent

The teacher's **Test with AI Agent** button sends the saved instructions, learning objectives, requirements and rubric to `POST /assignments/review`. It is separate from student submission analysis and does not change or grade student work. It uses excerpts from the assignment's course only. Assignment attachment contents are not read.

- `ready`: No actionable issue was found in the material reviewed; the findings list can be empty.
- `revise`: The review found something to clarify. The page shows the exact assignment quote and, when the finding cites a course excerpt, the quote and page of that material.
- `no_source`: The available excerpts are insufficient, the full instructions exceed the review budget, or the analysis could not verify its findings. This does not mean the assignment is wrong.

The service checks the origin and text of every quoted finding before sending it to the web app. A separate model pass checks whether the proposed finding is supported by the full saved assignment and its evidence. This reduces unsupported comments but does not guarantee that the model finds every issue.

The known Library Management Database case also has a narrow text check: if the assignment lists tables and asks for books and their authors without explaining where author data comes from, it asks the teacher to clarify. It does not demand `Authors` or `BookAuthors`; a field, a relational design, or leaving the decision to students explicitly can all be valid. This check defers to the model when other saved text already mentions authors, the schema is explicitly open, or the assignment has unread attachments.

Run the three HTTP integration cases with real local Ollama and BGE:

```sh
cd ai-service
RUN_OLLAMA_TESTS=1 python -m pytest -q -s tests/test_assignment_review_live.py
```

The cases use an isolated course index and check the original missing author-data requirement, an assignment that supplies it through a saved requirement, and a course with no indexed material.

To run the same workflow through ASP.NET, start the Python service with a fresh temporary `VECTOR_DB_PATH`, then run:

```sh
EDUPILOT_ASSIGNMENT_REVIEW_LIVE_AI_URL=http://127.0.0.1:8013/ \
  dotnet test tests/HomeworkPlatform.Web.Tests --filter FullyQualifiedName~LiveAssignmentReviewTests
```

Use the port of that isolated Python service. This test indexes its own course material.
