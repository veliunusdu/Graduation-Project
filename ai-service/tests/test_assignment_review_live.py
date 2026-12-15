import os
from time import perf_counter

import pytest
from fastapi.testclient import TestClient

from api import main
from rag.embedding import OllamaEmbeddingClient
from rag.pipeline import DocumentPipeline
from rag.vector_store import SQLiteVectorStore
from schemas.context import AgentContext

pytestmark = [
    pytest.mark.ollama,
    pytest.mark.skipif(os.getenv("RUN_OLLAMA_TESTS") != "1", reason="Requires local Ollama chat and BGE models."),
]

DESCRIPTION = """Design a database for a university library.

1. Create Books, Members and Loans tables.
2. Define primary and foreign keys.
3. Add at least five books, three members and five loan records.
4. Write SQL queries that:
   - List all books and their authors.
   - Show each loan with the member's name and book title.
   - Find books that have not been returned.
   - Count the number of loans for each member.
5. Briefly explain the relationships between your tables.

Submit your SQL file and a short explanation in PDF or Word format.
You may combine multiple files into a ZIP archive."""

MATERIAL = """LIBRARY MANAGEMENT DATABASE DESIGN
A library management database stores information about books, authors, members and loans.
Books contains BookId and Title. Members contains MemberId and Name.
Loans references Books and Members and stores the return date.
The query listing books with their authors needs stored author data and a way to associate it with the books.
For books with multiple authors, one example uses two tables: Authors stores names, and BookAuthors links authors to books.
If there is exactly one author per book, an author field on Books is also sufficient for the author list.
Use primary and foreign keys and show SQL queries about loans and authors."""


@pytest.fixture(scope="module")
def library_store(tmp_path_factory):
    store = SQLiteVectorStore(tmp_path_factory.mktemp("assignment-review") / "vectors.db")
    embedder = OllamaEmbeddingClient()
    DocumentPipeline(embedder=embedder, store=store).process(
        content=MATERIAL.encode(), filename="library-notes.txt", material_id=51,
        context=AgentContext(course_id=17, education_level="University", grade_level=2),
    )
    return store, embedder


@pytest.mark.parametrize("case", ["missing_author_data", "complete", "no_course_material"])
def test_assignment_review_http_with_real_ollama(case, library_store, monkeypatch):
    store, embedder = library_store
    monkeypatch.setattr(main.retrieval_service, "store", store)
    monkeypatch.setattr(main.retrieval_service, "embedder", embedder)
    payload = {
        "title": "Library Management Database",
        "description": DESCRIPTION,
        "context": {"course_id": 18 if case == "no_course_material" else 17,
                    "education_level": "University", "grade_level": 2},
    }
    if case == "complete":
        payload["requirements"] = [
            {"title": "Author data", "description": "Store exactly one author name per book in Books.Author.", "weight": 100}
        ]
    with TestClient(main.app) as client:
        start = perf_counter()
        response = client.post("/assignments/review", json=payload)
        print(f"{case}: {perf_counter() - start:.2f}s {response.text}")
    assert response.status_code == 200
    result = response.json()
    if case == "missing_author_data":
        assert result["status"] == "revise"
        issue = next(item for item in result["finding_evidence"] if "authors" in item["assignment_quote"])
        assert issue["assignment_quote"] in DESCRIPTION
        assert any(marker in issue["issue"].casefold() for marker in ("yazar", "author"))
        for finding in result["finding_evidence"]:
            if source := finding["course"]:
                assert source["material_id"] == 51 and source["quote"] in MATERIAL
    else:
        assert result["status"] == ("ready" if case == "complete" else "no_source")
        assert not result["findings"] and not result["finding_evidence"]
