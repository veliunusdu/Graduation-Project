"""Start with the team's shared document index on a computer that has none yet."""

import os
import shutil
from pathlib import Path

SERVICE_ROOT = Path(__file__).resolve().parents[1]
DEFAULT_INDEX = SERVICE_ROOT / "data" / "vector_store.db"
SHARED_INDEX = SERVICE_ROOT.parent / "shared-db" / "ai-service" / "vector_store.db"


def copy_if_missing(target: Path, shared: Path = SHARED_INDEX) -> bool:
    """Copy the shared index to ``target``; an existing index is never touched."""
    if target.exists() or not shared.is_file():
        return False
    target.parent.mkdir(parents=True, exist_ok=True)
    # Files left beside a deleted index would be applied to the new one.
    for suffix in ("-wal", "-shm"):
        target.with_name(target.name + suffix).unlink(missing_ok=True)
    partial = target.with_name(target.name + ".partial")
    shutil.copyfile(shared, partial)
    os.replace(partial, target)
    return True
