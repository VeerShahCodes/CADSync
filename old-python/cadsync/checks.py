"""Pre-commit checks.

Each check is a function `(selected, all_statuses) -> list[CheckIssue]`.
* `selected`: statuses of the files the user is about to commit.
* `all_statuses`: statuses of every file in the project, so a check can see
  changed files that were *not* selected.

An issue with level "error" blocks the commit. A "warning" is shown to the user,
who can still go ahead.

Planned: `check_assembly_dependencies` warns when an .iam being committed
references parts that are new or modified locally but not selected.
"""

from __future__ import annotations

from collections.abc import Callable, Sequence
from dataclasses import dataclass

from .models import FileState, FileStatus


@dataclass
class CheckIssue:
    level: str  # "warning" or "error"
    path: str
    message: str

    def __str__(self) -> str:
        return f"{self.path}: {self.message}"


CommitCheck = Callable[[Sequence[FileStatus], Sequence[FileStatus]], list[CheckIssue]]


def check_unlocked_edits(
    selected: Sequence[FileStatus], all_statuses: Sequence[FileStatus]
) -> list[CheckIssue]:
    return [
        CheckIssue(
            "warning",
            s.path,
            "you changed this file without locking it first. Make sure nobody else edited it.",
        )
        for s in selected
        if s.unlocked_edit and s.state != FileState.NEW
    ]


def check_unselected_new_files_next_to_assemblies(
    selected: Sequence[FileStatus], all_statuses: Sequence[FileStatus]
) -> list[CheckIssue]:
    """A cheap stand-in for a real dependency check.

    If you commit an assembly while NEW part files in the same folder (or below
    it) are left out, the assembly probably references them and would break for
    everyone else.
    """
    selected_keys = {s.path.casefold() for s in selected}
    asm_dirs = {
        s.path.rsplit("/", 1)[0].casefold() if "/" in s.path else ""
        for s in selected
        if s.path.casefold().endswith(".iam") and s.state != FileState.DELETED
    }
    if not asm_dirs:
        return []
    issues = []
    for s in all_statuses:
        if s.state != FileState.NEW or s.path.casefold() in selected_keys:
            continue
        if not s.path.casefold().endswith((".ipt", ".iam")):
            continue
        folder = s.path.rsplit("/", 1)[0].casefold() if "/" in s.path else ""
        if any(folder == d or folder.startswith(d + "/") or d == "" for d in asm_dirs):
            issues.append(
                CheckIssue(
                    "warning",
                    s.path,
                    "is new and not selected, but an assembly in the same folder is being "
                    "committed. If the assembly uses it, teammates will get a missing-file error.",
                )
            )
    return issues


DEFAULT_CHECKS: list[CommitCheck] = [
    check_unlocked_edits,
    check_unselected_new_files_next_to_assemblies,
]
