"""The interface between the CADSync core and wherever the remote lives.

v1 ships `FolderBackend` (a folder synced by Google Drive for Desktop). A Google
Drive API backend can be added later by implementing this class. The core
(`cadsync.repo`) never touches the remote except through these methods.
"""

from __future__ import annotations

from abc import ABC, abstractmethod
from collections.abc import Iterator
from pathlib import Path

from ..models import Commit, Lock


class RemoteError(Exception):
    """Something is wrong with the remote (not initialized, unreachable, ...)."""


class RemoteBackend(ABC):
    # -- setup -----------------------------------------------------------------

    @abstractmethod
    def describe(self) -> str:
        """Human-readable location, e.g. a folder path."""

    @abstractmethod
    def is_initialized(self) -> bool: ...

    @abstractmethod
    def initialize(self, project_name: str, created_by: str) -> None:
        """Create the `.cadsync` metadata. Must be safe to call when already initialized."""

    @abstractmethod
    def ignore_patterns(self) -> list[str]:
        """Extra team-wide ignore patterns (from `.cadsyncignore`)."""

    # -- commits -------------------------------------------------------------

    @abstractmethod
    def list_commits(self) -> list[Commit]:
        """All commits, oldest first, sorted by (timestamp, id), de-duplicated by id."""

    @abstractmethod
    def write_commit(self, commit: Commit) -> None: ...

    # -- locks -----------------------------------------------------------------

    @abstractmethod
    def list_locks(self) -> list[Lock]:
        """Every lock record, including losing records from simultaneous lock races."""

    @abstractmethod
    def write_lock(self, lock: Lock) -> None: ...

    @abstractmethod
    def delete_lock(self, lock: Lock) -> None:
        """Delete the record(s) for this (path, user) pair."""

    # -- working files (the latest version of every file) ---------------------

    @abstractmethod
    def iter_files(self) -> Iterator[str]:
        """Relative posix paths of every non-ignored working file on the remote."""

    @abstractmethod
    def file_hash(self, path: str) -> str | None:
        """SHA-256 of the remote working file, or None if it doesn't exist."""

    @abstractmethod
    def download_file(self, path: str, dest: Path) -> None:
        """Copy the remote working file to the local path `dest` (overwriting it)."""

    @abstractmethod
    def upload_file(self, src: Path, path: str) -> None:
        """Atomically replace (or create) the remote working file with local `src`."""

    @abstractmethod
    def delete_file(self, path: str) -> None: ...

    # -- archived versions (content-addressed by SHA-256) -------------------

    @abstractmethod
    def has_version(self, sha256: str) -> bool: ...

    @abstractmethod
    def archive_file(self, path: str, sha256: str) -> None:
        """Copy the current remote working file into the version archive under `sha256`."""

    @abstractmethod
    def download_version(self, sha256: str, dest: Path) -> None: ...
