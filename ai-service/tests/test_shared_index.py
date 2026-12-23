from rag.shared_index import SHARED_INDEX, copy_if_missing
from rag.vector_store import SQLiteVectorStore


def test_shared_index_is_used_only_when_there_is_no_index(tmp_path):
    target = tmp_path / "data" / "vector_store.db"
    target.parent.mkdir()
    (target.parent / "vector_store.db-wal").write_bytes(b"old")
    assert copy_if_missing(target)
    assert SQLiteVectorStore(target).get_for_material(1)
    target.write_bytes(b"mine")
    assert not copy_if_missing(target)
    assert target.read_bytes() == b"mine"


def test_missing_shared_index_is_not_an_error(tmp_path):
    assert not copy_if_missing(tmp_path / "a.db", tmp_path / "none.db")
    assert SHARED_INDEX.is_file()
