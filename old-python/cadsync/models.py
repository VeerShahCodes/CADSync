"""Data classes shared by the core, the CLI and the GUI, plus their JSON formats.

See docs/DESIGN.md for the on-disk formats.
"""

from __future__ import annotations

from dataclasses import dataclass, field
from enum import Enum

FORMAT_VERSION = 1


def path_key(path: str) -> str:
    """Key used to compare paths. Windows paths are case-insensitive."""
    return normalize_relpath(path).casefold()


def normalize_relpath(path: str) -> str:
    """Relative path with forward slashes and no leading './' or slashes."""
    p = path.replace("\\", "/")
    while p.startswith("./"):
        p = p[2:]
    return p.strip("/")


@dataclass(frozen=True)
class User:
    id: str
    name: str


class Action(str, Enum):
    ADDED = "added"
    MODIFIED = "modified"
    DELETED = "deleted"


@dataclass
class CommitFile:
    path: str
    action: Action
    hash: str | None
    previous_hash: str | None = None
    size: int | None = None

    def to_json(self) -> dict:
        return {
            "path": self.path,
            "action": self.action.value,
            "hash": self.hash,
            "previous_hash": self.previous_hash,
            "size": self.size,
        }

    @classmethod
    def from_json(cls, d: dict) -> CommitFile:
        return cls(
            path=normalize_relpath(d["path"]),
            action=Action(d["action"]),
            hash=d.get("hash"),
            previous_hash=d.get("previous_hash"),
            size=d.get("size"),
        )


@dataclass
class Commit:
    id: str
    parent: str | None
    author_id: str
    author_name: str
    timestamp: str  # ISO-8601 UTC, e.g. 2026-12-02T15:04:05.123Z
    message: str
    files: list[CommitFile] = field(default_factory=list)
    machine: str = ""

    def to_json(self) -> dict:
        return {
            "format_version": FORMAT_VERSION,
            "id": self.id,
            "parent": self.parent,
            "author_id": self.author_id,
            "author_name": self.author_name,
            "machine": self.machine,
            "timestamp": self.timestamp,
            "message": self.message,
            "files": [f.to_json() for f in self.files],
        }

    @classmethod
    def from_json(cls, d: dict) -> Commit:
        return cls(
            id=d["id"],
            parent=d.get("parent"),
            author_id=d["author_id"],
            author_name=d.get("author_name", "?"),
            machine=d.get("machine", ""),
            timestamp=d["timestamp"],
            message=d.get("message", ""),
            files=[CommitFile.from_json(f) for f in d.get("files", [])],
        )

    @property
    def sort_key(self) -> tuple[str, str]:
        return (self.timestamp, self.id)

    @property
    def summary(self) -> str:
        """First line of the message."""
        return self.message.strip().splitlines()[0] if self.message.strip() else ""


@dataclass
class Lock:
    path: str
    user_id: str
    user_name: str
    locked_at: str
    machine: str = ""
    note: str = ""

    def to_json(self) -> dict:
        return {
            "format_version": FORMAT_VERSION,
            "path": self.path,
            "user_id": self.user_id,
            "user_name": self.user_name,
            "machine": self.machine,
            "locked_at": self.locked_at,
            "note": self.note,
        }

    @classmethod
    def from_json(cls, d: dict) -> Lock:
        return cls(
            path=normalize_relpath(d["path"]),
            user_id=d["user_id"],
            user_name=d.get("user_name", "?"),
            machine=d.get("machine", ""),
            locked_at=d["locked_at"],
            note=d.get("note", ""),
        )

    @property
    def sort_key(self) -> tuple[str, str]:
        return (self.locked_at, self.user_id)


@dataclass
class HeadEntry:
    """The latest committed version of one file."""

    path: str
    hash: str
    commit: Commit


class FileState(str, Enum):
    UP_TO_DATE = "up_to_date"
    MODIFIED = "modified"  # changed locally
    NEW = "new"  # exists only locally
    DELETED = "deleted"  # deleted locally
    OUT_OF_DATE = "out_of_date"  # someone committed a newer version (or added/deleted it)
    CONFLICT = "conflict"  # changed locally AND someone else committed a newer version

    @property
    def label(self) -> str:
        return _STATE_LABELS[self]


_STATE_LABELS = {
    FileState.UP_TO_DATE: "Up to date",
    FileState.MODIFIED: "Modified locally",
    FileState.NEW: "New",
    FileState.DELETED: "Deleted locally",
    FileState.OUT_OF_DATE: "Out of date",
    FileState.CONFLICT: "Conflict",
}

LOCAL_CHANGE_STATES = {FileState.MODIFIED, FileState.NEW, FileState.DELETED}


@dataclass
class FileStatus:
    path: str
    state: FileState
    local_hash: str | None
    base_hash: str | None
    remote_hash: str | None
    lock: Lock | None = None
    locked_by_me: bool = False
    last_commit: Commit | None = None  # commit that produced the remote version

    @property
    def locked_by_other(self) -> bool:
        return self.lock is not None and not self.locked_by_me

    @property
    def unlocked_edit(self) -> bool:
        """You changed an existing file without checking it out first."""
        return (
            self.state in (FileState.MODIFIED, FileState.DELETED, FileState.CONFLICT)
            and not self.locked_by_me
        )

    @property
    def has_local_changes(self) -> bool:
        return self.state in LOCAL_CHANGE_STATES or self.state == FileState.CONFLICT

    @property
    def remote_deleted(self) -> bool:
        return self.state == FileState.OUT_OF_DATE and self.remote_hash is None

    def describe(self) -> str:
        """Human-readable status, including the remote side of the change."""
        if self.state == FileState.OUT_OF_DATE:
            if self.remote_hash is None:
                return "Out of date (deleted on remote)"
            if self.local_hash is None:
                return "Out of date (new on remote)"
        return self.state.label

    def lock_text(self) -> str:
        if self.lock is None:
            return ""
        if self.locked_by_me:
            return "Locked by you"
        return f"Locked by {self.lock.user_name}"

    def to_json(self) -> dict:
        return {
            "path": self.path,
            "state": self.state.value,
            "local_hash": self.local_hash,
            "base_hash": self.base_hash,
            "remote_hash": self.remote_hash,
            "lock": self.lock.to_json() if self.lock else None,
            "locked_by_me": self.locked_by_me,
            "unlocked_edit": self.unlocked_edit,
            "last_commit": self.last_commit.id if self.last_commit else None,
        }


@dataclass
class OperationResult:
    """Outcome of a multi-file operation (pull, lock, unlock, restore)."""

    done: list[str] = field(default_factory=list)
    skipped: dict[str, str] = field(default_factory=dict)  # path -> reason
    errors: dict[str, str] = field(default_factory=dict)  # path -> error message
    warnings: list[str] = field(default_factory=list)
    backups: list[str] = field(default_factory=list)  # absolute paths of backup copies

    @property
    def ok(self) -> bool:
        return not self.errors

    def summary_lines(self) -> list[str]:
        lines = [f"✓ {p}" for p in self.done]
        lines += [f"– {p}: {r}" for p, r in self.skipped.items()]
        lines += [f"✗ {p}: {e}" for p, e in self.errors.items()]
        lines += [f"! {w}" for w in self.warnings]
        if self.backups:
            lines.append(f"Backed up {len(self.backups)} local file(s) to .cadsync/backups")
        return lines
