"""File-system helpers: hashing, atomic writes and copies, retries, folder walking."""

from __future__ import annotations

import hashlib
import json
import os
import shutil
import sys
import time
import uuid
from collections.abc import Callable, Iterator
from datetime import datetime, timezone
from pathlib import Path
from typing import TypeVar

T = TypeVar("T")

TEMP_PREFIX = "~cadsync-"
_CHUNK = 1024 * 1024


def sha256_file(path: Path) -> str:
    h = hashlib.sha256()
    with open(path, "rb") as f:
        while chunk := f.read(_CHUNK):
            h.update(chunk)
    return h.hexdigest()


def now_iso() -> str:
    """Current UTC time, ISO-8601 with milliseconds, e.g. 2026-12-02T15:04:05.123Z."""
    return datetime.now(timezone.utc).strftime("%Y-%m-%dT%H:%M:%S.%f")[:-3] + "Z"


def parse_iso(ts: str) -> datetime:
    return datetime.fromisoformat(ts.replace("Z", "+00:00"))


def format_local_time(ts: str) -> str:
    """ISO UTC timestamp -> 'YYYY-MM-DD HH:MM' in the computer's local time zone."""
    try:
        return parse_iso(ts).astimezone().strftime("%Y-%m-%d %H:%M")
    except ValueError:
        return ts


def retry(fn: Callable[[], T], attempts: int = 6, delay: float = 0.15) -> T:
    """Retry an operation that can fail briefly on Windows.

    Google Drive, antivirus and the Windows indexer often hold a file open for
    a moment, which makes os.replace/remove raise PermissionError.
    """
    for i in range(attempts):
        try:
            return fn()
        except PermissionError:
            if i == attempts - 1:
                raise
            time.sleep(delay * (2**i))
    raise AssertionError("unreachable")


def _temp_path_in(directory: Path, suffix: str = ".tmp") -> Path:
    return directory / f"{TEMP_PREFIX}{uuid.uuid4().hex}{suffix}"


def atomic_write_bytes(path: Path, data: bytes) -> None:
    """Write to a temp file in the same folder, then rename over the target."""
    path.parent.mkdir(parents=True, exist_ok=True)
    tmp = _temp_path_in(path.parent)
    try:
        with open(tmp, "wb") as f:
            f.write(data)
            f.flush()
            os.fsync(f.fileno())
        retry(lambda: os.replace(tmp, path))
    finally:
        if tmp.exists():
            _silent_unlink(tmp)


def atomic_write_json(path: Path, data: object) -> None:
    text = json.dumps(data, indent=2, ensure_ascii=False) + "\n"
    atomic_write_bytes(path, text.encode("utf-8"))


def read_json(path: Path) -> object:
    with open(path, encoding="utf-8") as f:
        return json.load(f)


def copy_to_temp(src: Path, dest_dir: Path) -> Path:
    """Copy src into a temp file inside dest_dir (same volume as the final target)."""
    dest_dir.mkdir(parents=True, exist_ok=True)
    tmp = _temp_path_in(dest_dir)
    try:
        shutil.copy2(src, tmp)
    except BaseException:
        _silent_unlink(tmp)
        raise
    return tmp


def replace_file(tmp: Path, dest: Path) -> None:
    """Move a temp file over dest (atomic on the same volume)."""
    dest.parent.mkdir(parents=True, exist_ok=True)
    try:
        retry(lambda: os.replace(tmp, dest))
    except BaseException:
        _silent_unlink(tmp)
        raise


def atomic_copy(src: Path, dest: Path) -> None:
    replace_file(copy_to_temp(src, dest.parent), dest)


def remove_file(path: Path) -> None:
    def _rm() -> None:
        try:
            path.unlink()
        except FileNotFoundError:
            pass

    retry(_rm)


def _silent_unlink(path: Path) -> None:
    try:
        path.unlink()
    except OSError:
        pass


def remove_empty_parents(path: Path, stop_at: Path) -> None:
    """Remove empty folders above `path`, up to (not including) `stop_at`."""
    parent = path.parent
    stop = stop_at.resolve()
    while parent.resolve() != stop and stop in parent.resolve().parents:
        try:
            parent.rmdir()
        except OSError:
            return
        parent = parent.parent


def walk_files(root: Path, is_ignored: Callable[[str], bool]) -> Iterator[tuple[str, Path]]:
    """Yield (relative posix path, absolute path) for every non-ignored file."""
    root = Path(root)
    for dirpath, dirnames, filenames in os.walk(root):
        rel_dir = Path(dirpath).relative_to(root).as_posix()
        rel_dir = "" if rel_dir == "." else rel_dir
        # Prune ignored folders in place so os.walk doesn't descend into them.
        dirnames[:] = [
            d for d in dirnames if not is_ignored(f"{rel_dir}/{d}/" if rel_dir else f"{d}/")
        ]
        for name in filenames:
            rel = f"{rel_dir}/{name}" if rel_dir else name
            if not is_ignored(rel):
                yield rel, Path(dirpath) / name


def set_hidden(path: Path) -> None:
    """Mark a file or folder hidden in Windows Explorer (no-op elsewhere)."""
    if sys.platform != "win32":
        return
    try:
        import ctypes

        FILE_ATTRIBUTE_HIDDEN = 0x02
        attrs = ctypes.windll.kernel32.GetFileAttributesW(str(path))
        if attrs != -1:
            ctypes.windll.kernel32.SetFileAttributesW(str(path), attrs | FILE_ATTRIBUTE_HIDDEN)
    except Exception:
        pass
