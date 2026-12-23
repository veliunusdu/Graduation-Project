import json
import math
import sqlite3
from contextlib import closing
from pathlib import Path
from threading import RLock
from typing import Callable, Protocol

from config.settings import settings
from rag.embedding import embedding_client
from rag.shared_index import DEFAULT_INDEX, copy_if_missing
from schemas.document import ProcessedChunk, RetrievedChunk


class VectorStoreError(RuntimeError):
    """Raised when persistent vector storage cannot complete an operation."""


class IndexCompatibilityError(VectorStoreError):
    """The stored vectors require a rebuild with the configured model."""


class VectorStore(Protocol):
    def add(self, chunks: list[ProcessedChunk]) -> None:
        """Accept embedded chunks for persistence by the vector-store adapter."""

    def search(
        self,
        *,
        course_id: int,
        query_embedding: list[float],
        top_k: int,
    ) -> list[RetrievedChunk]:
        """Return only the most similar chunks belonging to one course."""

    def search_materials(
        self,
        *,
        material_ids: list[int],
        education_level: str,
        grade_level: int,
        query_embedding: list[float],
        top_k: int,
    ) -> list[RetrievedChunk]:
        """Search only explicitly authorized compatible material identifiers."""


class InMemoryVectorStore:
    """Small test adapter implementing the same contract as the persistent store."""

    def __init__(self):
        self._chunks: dict[str, ProcessedChunk] = {}
        self._lock = RLock()

    def add(self, chunks: list[ProcessedChunk]) -> None:
        material_ids = {chunk.metadata.material_id for chunk in chunks}
        with self._lock:
            self._chunks = {
                chunk_id: existing
                for chunk_id, existing in self._chunks.items()
                if existing.metadata.material_id not in material_ids
            }
            for chunk in chunks:
                self._chunks[chunk.metadata.chunk_id] = chunk

    def search(
        self,
        *,
        course_id: int,
        query_embedding: list[float],
        top_k: int,
    ) -> list[RetrievedChunk]:
        _validate_search(course_id, query_embedding, top_k)
        with self._lock:
            candidates = [
                chunk
                for chunk in self._chunks.values()
                if chunk.metadata.course_id == course_id
            ]
        return _rank_chunks(candidates, query_embedding, top_k)

    def search_materials(
        self,
        *,
        material_ids: list[int],
        education_level: str,
        grade_level: int,
        query_embedding: list[float],
        top_k: int,
    ) -> list[RetrievedChunk]:
        _validate_material_search(
            material_ids, education_level, grade_level, query_embedding, top_k
        )
        allowed = set(material_ids)
        with self._lock:
            candidates = [
                chunk
                for chunk in self._chunks.values()
                if chunk.metadata.material_id in allowed
                and chunk.metadata.education_level == education_level
                and chunk.metadata.grade_level == grade_level
            ]
        return _rank_chunks(candidates, query_embedding, top_k)

    def get_for_material(self, material_id: int) -> list[ProcessedChunk]:
        with self._lock:
            return [
                chunk
                for chunk in self._chunks.values()
                if chunk.metadata.material_id == material_id
            ]

    def clear(self) -> None:
        with self._lock:
            self._chunks.clear()


class SQLiteVectorStore:
    """Persistent SQLite vector store with course-scoped cosine retrieval."""

    def __init__(self, database_path: str | Path, *, model_identity: Callable[[], str] | None = None):
        self.model_identity = model_identity
        self.database_path = Path(database_path)
        self.database_path.parent.mkdir(parents=True, exist_ok=True)
        self._lock = RLock()
        self._initialize()

    def _connect(self) -> sqlite3.Connection:
        connection = sqlite3.connect(self.database_path, timeout=30)
        connection.row_factory = sqlite3.Row
        return connection

    def _initialize(self) -> None:
        try:
            with closing(self._connect()) as connection, connection:
                connection.execute("PRAGMA journal_mode=WAL")
                connection.execute("CREATE TABLE IF NOT EXISTS index_identity (id INTEGER PRIMARY KEY CHECK (id = 1), model TEXT NOT NULL)")
                connection.execute(
                    """
                    CREATE TABLE IF NOT EXISTS vector_chunks (
                        chunk_id TEXT PRIMARY KEY,
                        course_id INTEGER NOT NULL,
                        education_level TEXT NOT NULL,
                        grade_level INTEGER NOT NULL,
                        material_id INTEGER NOT NULL,
                        page_number INTEGER NOT NULL,
                        text TEXT NOT NULL,
                        embedding TEXT NOT NULL,
                        embedding_dimensions INTEGER NOT NULL
                    )
                    """
                )
                connection.execute(
                    """
                    CREATE INDEX IF NOT EXISTS ix_vector_chunks_course_id
                    ON vector_chunks(course_id)
                    """
                )
                connection.execute(
                    """
                    CREATE INDEX IF NOT EXISTS ix_vector_chunks_material_id
                    ON vector_chunks(material_id)
                    """
                )
        except sqlite3.Error as exc:
            raise VectorStoreError("Could not initialize the vector database.") from exc

    def _check_identity(self, connection, identity, *, write: bool) -> None:
        if identity is None:
            return
        row = connection.execute("SELECT model FROM index_identity WHERE id = 1").fetchone()
        if row is not None:
            if row["model"] != identity:
                raise IndexCompatibilityError("Embedding model changed. Reindex materials in a new vector database.")
            return
        if connection.execute("SELECT 1 FROM vector_chunks LIMIT 1").fetchone():
            raise IndexCompatibilityError("The vector database has no model identity. Reindex materials in a new vector database.")
        if write:
            connection.execute("INSERT INTO index_identity (id, model) VALUES (1, ?)", (identity,))

    def add(self, chunks: list[ProcessedChunk]) -> None:
        if not chunks:
            return
        for chunk in chunks:
            _validate_embedding(chunk.embedding)

        material_ids = sorted({chunk.metadata.material_id for chunk in chunks})
        placeholders = ",".join("?" for _ in material_ids)
        rows = [
            (
                chunk.metadata.chunk_id,
                chunk.metadata.course_id,
                chunk.metadata.education_level,
                chunk.metadata.grade_level,
                chunk.metadata.material_id,
                chunk.metadata.page_number,
                chunk.text,
                json.dumps(chunk.embedding, separators=(",", ":")),
                len(chunk.embedding),
            )
            for chunk in chunks
        ]

        identity = self.model_identity() if self.model_identity else None
        try:
            with self._lock, closing(self._connect()) as connection, connection:
                connection.execute("BEGIN IMMEDIATE")
                self._check_identity(connection, identity, write=True)
                connection.execute(
                    f"DELETE FROM vector_chunks WHERE material_id IN ({placeholders})",
                    material_ids,
                )
                connection.executemany(
                    """
                    INSERT INTO vector_chunks (
                        chunk_id, course_id, education_level, grade_level,
                        material_id, page_number, text, embedding,
                        embedding_dimensions
                    ) VALUES (?, ?, ?, ?, ?, ?, ?, ?, ?)
                    """,
                    rows,
                )
        except sqlite3.Error as exc:
            raise VectorStoreError("Could not persist document embeddings.") from exc

    def search(
        self,
        *,
        course_id: int,
        query_embedding: list[float],
        top_k: int,
    ) -> list[RetrievedChunk]:
        _validate_search(course_id, query_embedding, top_k)
        identity = self.model_identity() if self.model_identity else None
        try:
            with closing(self._connect()) as connection, connection:
                connection.execute("BEGIN")
                self._check_identity(connection, identity, write=False)
                rows = connection.execute(
                    """
                    SELECT chunk_id, course_id, education_level, grade_level,
                           material_id, page_number, text, embedding,
                           embedding_dimensions
                    FROM vector_chunks
                    WHERE course_id = ?
                    """,
                    (course_id,),
                ).fetchall()
        except sqlite3.Error as exc:
            raise VectorStoreError("Could not search document embeddings.") from exc

        candidates = []
        for row in rows:
            embedding = json.loads(row["embedding"])
            if row["embedding_dimensions"] != len(query_embedding):
                raise IndexCompatibilityError("Embedding dimensions do not match. Reindex materials in a new vector database.")
            candidates.append(
                ProcessedChunk(
                    text=row["text"],
                    metadata={
                        "course_id": row["course_id"],
                        "education_level": row["education_level"],
                        "grade_level": row["grade_level"],
                        "material_id": row["material_id"],
                        "page_number": row["page_number"],
                        "chunk_id": row["chunk_id"],
                    },
                    embedding=embedding,
                )
            )
        return _rank_chunks(candidates, query_embedding, top_k)

    def search_materials(
        self,
        *,
        material_ids: list[int],
        education_level: str,
        grade_level: int,
        query_embedding: list[float],
        top_k: int,
    ) -> list[RetrievedChunk]:
        _validate_material_search(
            material_ids, education_level, grade_level, query_embedding, top_k
        )
        identity = self.model_identity() if self.model_identity else None
        placeholders = ",".join("?" for _ in material_ids)
        try:
            with closing(self._connect()) as connection, connection:
                connection.execute("BEGIN")
                self._check_identity(connection, identity, write=False)
                rows = connection.execute(
                    f"""
                    SELECT chunk_id, course_id, education_level, grade_level,
                           material_id, page_number, text, embedding,
                           embedding_dimensions
                    FROM vector_chunks
                    WHERE material_id IN ({placeholders})
                      AND education_level = ?
                      AND grade_level = ?
                    """,
                    [*material_ids, education_level, grade_level],
                ).fetchall()
        except sqlite3.Error as exc:
            raise VectorStoreError("Could not search shared document embeddings.") from exc

        candidates = []
        for row in rows:
            embedding = json.loads(row["embedding"])
            if row["embedding_dimensions"] != len(query_embedding):
                raise IndexCompatibilityError(
                    "Embedding dimensions do not match. Reindex materials in a new vector database."
                )
            candidates.append(
                ProcessedChunk(
                    text=row["text"],
                    metadata={
                        "course_id": row["course_id"],
                        "education_level": row["education_level"],
                        "grade_level": row["grade_level"],
                        "material_id": row["material_id"],
                        "page_number": row["page_number"],
                        "chunk_id": row["chunk_id"],
                    },
                    embedding=embedding,
                )
            )
        return _rank_chunks(candidates, query_embedding, top_k)

    def get_for_material(self, material_id: int) -> list[ProcessedChunk]:
        try:
            with closing(self._connect()) as connection, connection:
                rows = connection.execute(
                    """
                    SELECT chunk_id, course_id, education_level, grade_level,
                           material_id, page_number, text, embedding
                    FROM vector_chunks
                    WHERE material_id = ?
                    ORDER BY chunk_id
                    """,
                    (material_id,),
                ).fetchall()
        except sqlite3.Error as exc:
            raise VectorStoreError("Could not read material embeddings.") from exc
        return [
            ProcessedChunk(
                text=row["text"],
                metadata={
                    "course_id": row["course_id"],
                    "education_level": row["education_level"],
                    "grade_level": row["grade_level"],
                    "material_id": row["material_id"],
                    "page_number": row["page_number"],
                    "chunk_id": row["chunk_id"],
                },
                embedding=json.loads(row["embedding"]),
            )
            for row in rows
        ]

    def count(self) -> int:
        try:
            with closing(self._connect()) as connection, connection:
                return connection.execute(
                    "SELECT COUNT(*) FROM vector_chunks"
                ).fetchone()[0]
        except sqlite3.Error as exc:
            raise VectorStoreError("Could not count document embeddings.") from exc


def _validate_embedding(embedding: list[float]) -> None:
    if not embedding or any(
        not isinstance(value, (int, float))
        or isinstance(value, bool)
        or not math.isfinite(value)
        for value in embedding
    ):
        raise ValueError("Embedding must be a non-empty finite numeric vector.")


def _validate_search(
    course_id: int,
    query_embedding: list[float],
    top_k: int,
) -> None:
    if course_id <= 0:
        raise ValueError("course_id must be positive.")
    if top_k <= 0:
        raise ValueError("top_k must be positive.")
    _validate_embedding(query_embedding)


def _validate_material_search(
    material_ids: list[int],
    education_level: str,
    grade_level: int,
    query_embedding: list[float],
    top_k: int,
) -> None:
    if not material_ids or len(set(material_ids)) != len(material_ids):
        raise ValueError("material_ids must be a non-empty unique list.")
    if any(material_id <= 0 for material_id in material_ids):
        raise ValueError("material_ids must be positive.")
    if education_level not in {"HighSchool", "University"}:
        raise ValueError("education_level is invalid.")
    if grade_level <= 0 or top_k <= 0:
        raise ValueError("grade_level and top_k must be positive.")
    _validate_embedding(query_embedding)


def _cosine_similarity(left: list[float], right: list[float]) -> float:
    if len(left) != len(right):
        raise ValueError("Embedding dimensions must match.")
    dot_product = sum(a * b for a, b in zip(left, right, strict=True))
    left_norm = math.sqrt(sum(value * value for value in left))
    right_norm = math.sqrt(sum(value * value for value in right))
    if left_norm == 0 or right_norm == 0:
        return 0.0
    return dot_product / (left_norm * right_norm)


def _rank_chunks(
    chunks: list[ProcessedChunk],
    query_embedding: list[float],
    top_k: int,
) -> list[RetrievedChunk]:
    ranked = [
        RetrievedChunk(
            text=chunk.text,
            score=_cosine_similarity(query_embedding, chunk.embedding),
            metadata=chunk.metadata,
        )
        for chunk in chunks
        if len(chunk.embedding) == len(query_embedding)
    ]
    ranked.sort(key=lambda item: (-item.score, item.metadata.chunk_id))
    return ranked[:top_k]


if settings.VECTOR_DB_PATH == DEFAULT_INDEX:
    copy_if_missing(DEFAULT_INDEX)
vector_store = SQLiteVectorStore(settings.VECTOR_DB_PATH, model_identity=embedding_client.model_identity)
