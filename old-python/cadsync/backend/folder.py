"""A plain folder used as the remote, kept in sync by Google Drive for Desktop."""

from __future__ import annotations

import hashlib
import json
import logging
import shutil
from collections.abc import Iterator
from pathlib import Path

from ..fsutil import (
    atomic_write_json,
    copy_to_temp,
    now_iso,
    read_json,
    remove_empty_parents,
    remove_file,
    replace_file,
    set_hidden,
    sha256_file,
    walk_files,
)
from ..ignore import IgnoreRules
from ..models import FORMAT_VERSION, Commit, Lock, normalize_relpath, path_key
from .base import RemoteBackend, RemoteError

log = logging.getLogger(__name__)

META_DIR = ".cadsync"
IGNORE_FILE = ".cadsyncignore"


def lock_file_stem(path: str, user_id: str) -> str:
    pk = hashlib.sha1(path_key(path).encode("utf-8")).hexdigest()[:16]
    return f"{pk}__{user_id}"


class FolderBackend(RemoteBackend):
    def __init__(self, root: Path | str):
        self.root = Path(root)
        self.meta = self.root / META_DIR
        self.commits_dir = self.meta / "commits"
        self.locks_dir = self.meta / "locks"
        self.versions_dir = self.meta / "versions"
        # Commit files never change, so parsed commits are cached by file name.
        self._commit_cache: dict[str, Commit | None] = {}

    # -- setup ---------------------------------------------------------------

    def describe(self) -> str:
        return str(self.root)

    def is_initialized(self) -> bool:
        return (self.meta / "remote.json").is_file()

    def _require(self) -> None:
        if not self.root.is_dir():
            raise RemoteError(
                f"Remote folder not found: {self.root}\n"
                "Is Google Drive for Desktop running and signed in?"
            )
        if not self.is_initialized():
            raise RemoteError(f"{self.root} is not a CADSync remote (no .cadsync/remote.json).")

    def initialize(self, project_name: str, created_by: str) -> None:
        if not self.root.is_dir():
            raise RemoteError(f"Remote folder not found: {self.root}")
        for d in (self.commits_dir, self.locks_dir, self.versions_dir):
            d.mkdir(parents=True, exist_ok=True)
        set_hidden(self.meta)
        if not self.is_initialized():
            atomic_write_json(
                self.meta / "remote.json",
                {
                    "format_version": FORMAT_VERSION,
                    "project_name": project_name,
                    "created_at": now_iso(),
                    "created_by": created_by,
                },
            )

    def project_name(self) -> str:
        try:
            return read_json(self.meta / "remote.json").get("project_name", "")
        except (OSError, json.JSONDecodeError):
            return ""

    def ignore_patterns(self) -> list[str]:
        f = self.root / IGNORE_FILE
        if f.is_file():
            return f.read_text(encoding="utf-8", errors="replace").splitlines()
        return []

    def _ignore_rules(self) -> IgnoreRules:
        return IgnoreRules(self.ignore_patterns())

    # -- commits -------------------------------------------------------------

    def list_commits(self) -> list[Commit]:
        self._require()
        by_id: dict[str, Commit] = {}
        for f in self.commits_dir.glob("*.json"):
            if f.name not in self._commit_cache:
                self._commit_cache[f.name] = self._read_commit(f)
            c = self._commit_cache[f.name]
            if c is not None:
                by_id.setdefault(c.id, c)  # Drive conflict copies have the same id
        return sorted(by_id.values(), key=lambda c: c.sort_key)

    @staticmethod
    def _read_commit(f: Path) -> Commit | None:
        try:
            return Commit.from_json(read_json(f))
        except (OSError, json.JSONDecodeError, KeyError, ValueError) as e:
            # Usually a file Drive hasn't finished downloading. Don't cache the failure.
            log.warning("Skipping unreadable commit file %s: %s", f, e)
            return None

    def write_commit(self, commit: Commit) -> None:
        self._require()
        compact = commit.timestamp.replace("-", "").replace(":", "").replace(".", "")
        atomic_write_json(self.commits_dir / f"{compact}_{commit.id}.json", commit.to_json())

    # -- locks -----------------------------------------------------------------

    def list_locks(self) -> list[Lock]:
        self._require()
        locks: dict[tuple[str, str], Lock] = {}
        for f in self.locks_dir.glob("*.json"):
            try:
                lock = Lock.from_json(read_json(f))
            except (OSError, json.JSONDecodeError, KeyError, ValueError) as e:
                log.warning("Skipping unreadable lock file %s: %s", f, e)
                continue
            k = (path_key(lock.path), lock.user_id)
            if k not in locks or lock.sort_key < locks[k].sort_key:
                locks[k] = lock
        return list(locks.values())

    def write_lock(self, lock: Lock) -> None:
        self._require()
        atomic_write_json(self.locks_dir / f"{lock_file_stem(lock.path, lock.user_id)}.json", lock.to_json())

    def delete_lock(self, lock: Lock) -> None:
        self._require()
        # Also remove Drive conflict copies like "<stem> (1).json".
        for f in self.locks_dir.glob(f"{lock_file_stem(lock.path, lock.user_id)}*.json"):
            remove_file(f)

    # -- working files -------------------------------------------------------

    def _abs(self, path: str) -> Path:
        rel = normalize_relpath(path)
        p = (self.root / rel).resolve()
        if self.root.resolve() not in p.parents:
            raise RemoteError(f"Path escapes the remote folder: {path}")
        return p

    def iter_files(self) -> Iterator[str]:
        self._require()
        rules = self._ignore_rules()
        for rel, _ in walk_files(self.root, rules.is_ignored):
            yield rel

    def file_hash(self, path: str) -> str | None:
        p = self._abs(path)
        return sha256_file(p) if p.is_file() else None

    def download_file(self, path: str, dest: Path) -> None:
        src = self._abs(path)
        if not src.is_file():
            raise FileNotFoundError(f"{path} is missing from the remote")
        shutil.copy2(src, dest)

    def upload_file(self, src: Path, path: str) -> None:
        dest = self._abs(path)
        replace_file(copy_to_temp(src, dest.parent), dest)

    def delete_file(self, path: str) -> None:
        p = self._abs(path)
        remove_file(p)
        remove_empty_parents(p, self.root)

    # -- versions --------------------------------------------------------------

    def _version_path(self, sha256: str) -> Path:
        return self.versions_dir / sha256[:2] / sha256

    def has_version(self, sha256: str) -> bool:
        return self._version_path(sha256).is_file()

    def archive_file(self, path: str, sha256: str) -> None:
        if self.has_version(sha256):
            return
        dest = self._version_path(sha256)
        replace_file(copy_to_temp(self._abs(path), dest.parent), dest)

    def download_version(self, sha256: str, dest: Path) -> None:
        src = self._version_path(sha256)
        if not src.is_file():
            raise FileNotFoundError(f"Version {sha256[:12]} is not in the archive")
        shutil.copy2(src, dest)
