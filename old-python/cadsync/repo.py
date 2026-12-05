"""The CADSync core: status, pull, lock/unlock, commit, history and restore.

This module has no GUI code. The CLI, the GUI and the tests all use `Repository`.
"""

from __future__ import annotations

import platform
import shutil
import uuid
from collections.abc import Callable, Iterable, Sequence
from dataclasses import dataclass, field
from datetime import datetime, timedelta
from pathlib import Path

from .backend.base import RemoteBackend
from .checks import DEFAULT_CHECKS, CheckIssue, CommitCheck
from .fsutil import (
    TEMP_PREFIX,
    format_local_time,
    now_iso,
    parse_iso,
    remove_empty_parents,
    remove_file,
    replace_file,
    sha256_file,
    walk_files,
)
from .ignore import IgnoreRules
from .localstate import LOCAL_DIR, LocalState
from .models import (
    Action,
    Commit,
    CommitFile,
    FileState,
    FileStatus,
    HeadEntry,
    Lock,
    OperationResult,
    User,
    normalize_relpath,
    path_key,
)


class CADSyncError(Exception):
    """An error with a message that is safe to show to the user."""


class CommitError(CADSyncError):
    def __init__(self, problems: Sequence[str]):
        self.problems = list(problems)
        super().__init__("\n".join(self.problems))


class RemoteNotSyncedError(CADSyncError):
    pass


NOT_SYNCED_MSG = (
    "the remote copy doesn't match the commit log yet. Google Drive is probably "
    "still syncing. Wait a minute and try again."
)


# ---------------------------------------------------------------------------
# Pure helpers (no I/O): easy to test and reuse in other backends.
# ---------------------------------------------------------------------------


def compute_head(commits: Iterable[Commit]) -> dict[str, HeadEntry]:
    """Replay commits (oldest first) into {path_key: latest version}."""
    head: dict[str, HeadEntry] = {}
    for c in commits:
        for f in c.files:
            k = path_key(f.path)
            if f.action == Action.DELETED or f.hash is None:
                head.pop(k, None)
            else:
                head[k] = HeadEntry(f.path, f.hash, c)
    return head


def effective_locks(locks: Iterable[Lock]) -> dict[str, Lock]:
    """The winning lock per path: earliest `locked_at`, ties broken by user id."""
    winners: dict[str, Lock] = {}
    for lock in sorted(locks, key=lambda lk: lk.sort_key):
        winners.setdefault(path_key(lock.path), lock)
    return winners


def _matches(key: str, wanted: set[str]) -> bool:
    """True if `key` is one of `wanted`, or inside a folder in `wanted`."""
    if key in wanted:
        return True
    return any(key.startswith(w + "/") for w in wanted)


@dataclass
class RemoteSnapshot:
    commits: list[Commit]
    head: dict[str, HeadEntry]
    locks: dict[str, Lock]  # winning lock per path key
    all_locks: list[Lock]

    @property
    def latest(self) -> Commit | None:
        return self.commits[-1] if self.commits else None


@dataclass
class CommitPreflight:
    selected: list[FileStatus]
    problems: list[str]  # these block the commit
    issues: list[CheckIssue] = field(default_factory=list)

    @property
    def blocking(self) -> list[str]:
        return self.problems + [str(i) for i in self.issues if i.level == "error"]

    @property
    def warnings(self) -> list[CheckIssue]:
        return [i for i in self.issues if i.level != "error"]


@dataclass
class CommitResult:
    commit: Commit
    warnings: list[str]


def init_remote(
    backend: RemoteBackend, user: User, project_name: str, import_existing: bool = True
) -> Commit | None:
    """Turn a folder into a CADSync remote.

    With `import_existing`, every file already in the folder (e.g. from the old
    FreeFileSync setup) is recorded in an "Initial import" commit, so it has
    history and shows as up to date for everyone.
    """
    backend.initialize(project_name, user.name)
    if not import_existing or backend.list_commits():
        return None
    files = []
    for rel in sorted(backend.iter_files(), key=str.casefold):
        h = backend.file_hash(rel)
        if h:
            files.append(CommitFile(rel, Action.ADDED, h, None, None))
    if not files:
        return None
    commit = Commit(
        id=uuid.uuid4().hex[:12],
        parent=None,
        author_id=user.id,
        author_name=user.name,
        timestamp=now_iso(),
        message="Initial import of existing files",
        files=files,
        machine=platform.node(),
    )
    backend.write_commit(commit)
    return commit


# ---------------------------------------------------------------------------


class Repository:
    """One person's local working folder, connected to a remote."""

    def __init__(
        self,
        local_root: Path | str,
        backend: RemoteBackend,
        user: User,
        machine: str | None = None,
        checks: list[CommitCheck] | None = None,
    ):
        self.root = Path(local_root)
        if not self.root.is_dir():
            raise CADSyncError(f"Local folder not found: {self.root}")
        self.backend = backend
        self.user = user
        self.machine = machine if machine is not None else platform.node()
        self.checks = DEFAULT_CHECKS if checks is None else checks
        self.state = LocalState(self.root)
        if not self.state.remote:
            self.state.remote = backend.describe()

    # -- paths ---------------------------------------------------------------

    def relpath(self, p: str | Path) -> str:
        """Accepts absolute paths inside the project, or relative ones."""
        pp = Path(p)
        if pp.is_absolute():
            try:
                return pp.resolve().relative_to(self.root.resolve()).as_posix()
            except ValueError:
                raise CADSyncError(f"{p} is not inside the project folder {self.root}") from None
        return normalize_relpath(str(p))

    def abspath(self, rel: str) -> Path:
        return self.root / normalize_relpath(rel)

    def _wanted(self, paths: Iterable[str | Path] | None) -> set[str] | None:
        if paths is None:
            return None
        return {path_key(self.relpath(p)) for p in paths}

    # -- reading state -------------------------------------------------------

    def snapshot(self) -> RemoteSnapshot:
        commits = self.backend.list_commits()
        all_locks = self.backend.list_locks()
        return RemoteSnapshot(commits, compute_head(commits), effective_locks(all_locks), all_locks)

    def _ignore_rules(self) -> IgnoreRules:
        return IgnoreRules(self.backend.ignore_patterns())

    def _scan_local(self, rules: IgnoreRules) -> dict[str, tuple[str, str]]:
        """{path_key: (relpath, sha256)} for every tracked-type file in the local folder."""
        found: dict[str, tuple[str, str]] = {}
        for rel, abspath in walk_files(self.root, rules.is_ignored):
            found[path_key(rel)] = (rel, self.state.hash_file(rel, abspath))
        self.state.prune_cache({rel for rel, _ in found.values()})
        return found

    def status(
        self,
        paths: Iterable[str | Path] | None = None,
        snapshot: RemoteSnapshot | None = None,
    ) -> list[FileStatus]:
        """Compare the local folder with the latest remote state.

        `paths` limits the result to those files (or folders). See
        docs/DESIGN.md, "Status rules", for the logic.
        """
        snap = snapshot or self.snapshot()
        rules = self._ignore_rules()
        local = self._scan_local(rules)
        base = self.state.base
        wanted = self._wanted(paths)

        keys = set(local) | set(snap.head) | set(base)
        results: list[FileStatus] = []
        changed = False
        for k in keys:
            if wanted is not None and not _matches(k, wanted):
                continue
            loc, b, r = local.get(k), base.get(k), snap.head.get(k)
            lh = loc[1] if loc else None
            bh = b.hash if b else None
            rh = r.hash if r else None
            path = loc[0] if loc else (r.path if r else b.path)  # type: ignore[union-attr]
            if loc is None and rules.is_ignored(path):
                continue  # e.g. a pattern was added to .cadsyncignore

            if lh == bh:
                state = FileState.UP_TO_DATE if rh == bh else FileState.OUT_OF_DATE
            elif rh == bh:
                if bh is None:
                    state = FileState.NEW
                elif lh is None:
                    state = FileState.DELETED
                else:
                    state = FileState.MODIFIED
            elif lh == rh:
                # Both sides have the same content (e.g. first link, or same change).
                state = FileState.UP_TO_DATE
                self.state.set_base(path, rh, r.commit.id if r else None)
                changed = True
            else:
                state = FileState.CONFLICT

            if state == FileState.UP_TO_DATE and lh is None:
                # Gone everywhere. Forget it.
                if b is not None:
                    self.state.set_base(path, None, None)
                    changed = True
                continue

            lock = snap.locks.get(k)
            results.append(
                FileStatus(
                    path=path,
                    state=state,
                    local_hash=lh,
                    base_hash=bh if state != FileState.UP_TO_DATE else rh,
                    remote_hash=rh,
                    lock=lock,
                    locked_by_me=lock is not None and lock.user_id == self.user.id,
                    last_commit=r.commit if r else None,
                )
            )
        if changed:
            self.state.save()
        else:
            self.state.save_cache()
        results.sort(key=lambda s: s.path.casefold())
        return results

    # -- file transfer helpers ---------------------------------------------

    def _fetch_into(self, dest: Path, expected: str, fetch: Callable[[Path], None]) -> None:
        """Fetch into a temp file next to `dest`, verify its SHA-256, then move it into place."""
        dest.parent.mkdir(parents=True, exist_ok=True)
        tmp = dest.parent / f"{TEMP_PREFIX}{uuid.uuid4().hex}.tmp"
        try:
            try:
                fetch(tmp)
            except FileNotFoundError:
                raise RemoteNotSyncedError(NOT_SYNCED_MSG) from None
            if sha256_file(tmp) != expected:
                raise RemoteNotSyncedError(NOT_SYNCED_MSG)
            replace_file(tmp, dest)
        finally:
            if tmp.exists():
                tmp.unlink()
        try:
            rel = dest.resolve().relative_to(self.root.resolve()).as_posix()
            self.state.remember_hash(rel, dest, expected)
        except ValueError:
            pass  # exported outside the project

    def _backup(self, rel: str, stamp: str) -> Path:
        src = self.abspath(rel)
        dest = self.root / LOCAL_DIR / "backups" / stamp / normalize_relpath(rel)
        dest.parent.mkdir(parents=True, exist_ok=True)
        shutil.copy2(src, dest)
        return dest

    @staticmethod
    def _stamp() -> str:
        return datetime.now().strftime("%Y%m%d-%H%M%S")

    # -- pull ----------------------------------------------------------------

    def pull(
        self,
        paths: Iterable[str | Path] | None = None,
        resolutions: dict[str, str] | None = None,
    ) -> OperationResult:
        """Bring out-of-date files up to date.

        Files with local changes are never overwritten silently. A conflict is
        skipped unless `resolutions[path]` is:
          * "theirs": back up the local file and take the remote version
          * "mine":   keep the local file; it becomes a change on top of the latest version
          * "skip":   (default) do nothing
        """
        res = OperationResult()
        res_by_key = {path_key(self.relpath(p)): v for p, v in (resolutions or {}).items()}
        stamp = self._stamp()
        for st in self.status(paths):
            if st.state == FileState.OUT_OF_DATE:
                self._apply_remote(st, res, backup_stamp=None)
            elif st.state == FileState.CONFLICT:
                choice = res_by_key.get(path_key(st.path), "skip")
                if choice == "theirs":
                    self._apply_remote(st, res, backup_stamp=stamp)
                elif choice == "mine":
                    self.state.set_base(
                        st.path, st.remote_hash, st.last_commit.id if st.last_commit else None
                    )
                    res.done.append(st.path)
                    res.warnings.append(
                        f"Kept your version of {st.path}. Commit it to replace the remote version."
                    )
                else:
                    who = st.last_commit.author_name if st.last_commit else "someone"
                    res.skipped[st.path] = f"conflict: you and {who} both changed it"
        self.state.save()
        return res

    def _apply_remote(self, st: FileStatus, res: OperationResult, backup_stamp: str | None) -> None:
        dest = self.abspath(st.path)
        try:
            if backup_stamp and dest.exists():
                res.backups.append(str(self._backup(st.path, backup_stamp)))
            if st.remote_hash is None:
                if dest.exists():
                    remove_file(dest)
                    remove_empty_parents(dest, self.root)
                self.state.set_base(st.path, None, None)
            else:
                remote_path = self._remote_path_of(st)
                self._fetch_into(
                    dest,
                    st.remote_hash,
                    lambda tmp: self.backend.download_file(remote_path, tmp),
                )
                self.state.set_base(st.path, st.remote_hash, st.last_commit.id if st.last_commit else None)
            res.done.append(st.path)
        except RemoteNotSyncedError as e:
            res.skipped[st.path] = str(e)
        except PermissionError:
            res.errors[st.path] = "the file is in use. Close it in Inventor and try again."
        except OSError as e:
            res.errors[st.path] = str(e)

    @staticmethod
    def _remote_path_of(st: FileStatus) -> str:
        """The path spelling the remote uses (case can differ from the local file)."""
        if st.last_commit:
            for f in st.last_commit.files:
                if path_key(f.path) == path_key(st.path):
                    return f.path
        return st.path

    # -- locks ---------------------------------------------------------------

    def lock(self, paths: Iterable[str | Path], note: str = "") -> OperationResult:
        """Check files out. Fails for files someone else has locked."""
        res = OperationResult()
        paths = list(paths)
        snap = self.snapshot()
        statuses = self.status(paths, snapshot=snap)
        self._report_unmatched(paths, statuses, res)
        written: list[Lock] = []
        for st in statuses:
            existing = snap.locks.get(path_key(st.path))
            if existing and existing.user_id != self.user.id:
                res.errors[st.path] = (
                    f"locked by {existing.user_name} since {format_local_time(existing.locked_at)}"
                )
                continue
            if existing:
                res.skipped[st.path] = "already locked by you"
                continue
            lock = Lock(st.path, self.user.id, self.user.name, now_iso(), self.machine, note)
            self.backend.write_lock(lock)
            written.append(lock)
            if st.state == FileState.OUT_OF_DATE:
                res.warnings.append(f"{st.path} has a newer version on the remote. Pull before editing.")
            elif st.state == FileState.CONFLICT:
                res.warnings.append(f"{st.path} is in conflict. Pull and choose a version first.")

        if written:
            # Someone may have locked the same file at the same moment. Re-read; earliest wins.
            winners = effective_locks(self.backend.list_locks())
            for lock in written:
                w = winners.get(path_key(lock.path))
                if w is None or w.user_id == self.user.id:
                    res.done.append(lock.path)
                else:
                    self.backend.delete_lock(lock)
                    res.errors[lock.path] = f"locked by {w.user_name} a moment earlier"
        return res

    def unlock(self, paths: Iterable[str | Path], force: bool = False) -> OperationResult:
        """Release your locks. `force=True` also breaks other people's locks."""
        res = OperationResult()
        snap = self.snapshot()
        requested = {path_key(self.relpath(p)): self.relpath(p) for p in paths}
        wanted = set(requested)
        records = [lk for lk in snap.all_locks if _matches(path_key(lk.path), wanted)]
        by_path: dict[str, list[Lock]] = {}
        for lk in records:
            by_path.setdefault(path_key(lk.path), []).append(lk)
        for k, rel in requested.items():
            if not any(_matches(pk, {k}) for pk in by_path):
                res.skipped[rel] = "not locked"

        released: list[str] = []
        for k, locks in by_path.items():
            winner = snap.locks[k]
            if winner.user_id != self.user.id and not force:
                res.errors[winner.path] = (
                    f"locked by {winner.user_name}. Ask them to unlock it, or force-unlock."
                )
                continue
            for lk in locks:
                if lk.user_id == self.user.id or force:
                    self.backend.delete_lock(lk)
            if winner.user_id != self.user.id:
                res.warnings.append(f"Broke {winner.user_name}'s lock on {winner.path}.")
            res.done.append(winner.path)
            released.append(winner.path)

        if released:
            for st in self.status(released, snapshot=snap):
                if st.has_local_changes:
                    res.warnings.append(f"You still have uncommitted changes to {st.path}.")
        return res

    def _report_unmatched(
        self, paths: Sequence[str | Path], statuses: Sequence[FileStatus], res: OperationResult
    ) -> None:
        keys = [path_key(s.path) for s in statuses]
        for p in paths:
            k = path_key(self.relpath(p))
            if not any(_matches(sk, {k}) for sk in keys):
                res.errors[self.relpath(p)] = "no such file locally or on the remote"

    # -- commit ----------------------------------------------------------------

    def preflight_commit(
        self, paths: Iterable[str | Path], snapshot: RemoteSnapshot | None = None
    ) -> CommitPreflight:
        """Check what would happen if these files were committed, without committing."""
        paths = list(paths)
        all_st = self.status(snapshot=snapshot)
        by_key = {path_key(s.path): s for s in all_st}
        selected: list[FileStatus] = []
        problems: list[str] = []
        seen: set[str] = set()

        for p in paths:
            rel = self.relpath(p)
            k = path_key(rel)
            if k in by_key:
                matches = [by_key[k]]
                explicit = True
            else:  # a folder: take only the files with changes
                matches = [s for sk, s in by_key.items() if sk.startswith(k + "/")]
                explicit = False
                if not matches:
                    problems.append(f"{rel}: no such file")
            for st in matches:
                sk = path_key(st.path)
                if sk in seen:
                    continue
                seen.add(sk)
                who = st.last_commit.author_name if st.last_commit else "someone"
                if st.state == FileState.UP_TO_DATE:
                    if explicit:
                        problems.append(f"{st.path}: no changes to commit")
                elif st.state == FileState.OUT_OF_DATE:
                    if explicit:
                        problems.append(f"{st.path}: {who} committed a newer version. Pull it first.")
                elif st.state == FileState.CONFLICT:
                    problems.append(
                        f"{st.path}: conflict, because you and {who} both changed it. "
                        "Pull and choose which version to keep."
                    )
                elif st.locked_by_other:
                    problems.append(
                        f"{st.path}: locked by {st.lock.user_name}. "  # type: ignore[union-attr]
                        "Ask them to commit or unlock it."
                    )
                else:
                    selected.append(st)

        if not selected and not problems:
            problems.append("Nothing to commit.")
        issues: list[CheckIssue] = []
        if selected:
            for check in self.checks:
                issues.extend(check(selected, all_st))
        return CommitPreflight(selected, problems, issues)

    def commit(
        self, paths: Iterable[str | Path], message: str, keep_locks: bool = False
    ) -> CommitResult:
        """Archive old versions, copy changed files to the remote, record the commit, release locks."""
        message = message.strip()
        if not message:
            raise CommitError(["A commit message is required."])
        pre = self.preflight_commit(paths)
        if pre.blocking:
            raise CommitError(pre.blocking)

        # Re-read the remote right before writing, in case someone committed meanwhile.
        fresh = self.snapshot()
        problems = []
        for st in pre.selected:
            k = path_key(st.path)
            r = fresh.head.get(k)
            if (r.hash if r else None) != st.base_hash:
                who = r.commit.author_name if r else "someone"
                problems.append(f"{st.path}: {who} just committed a newer version. Pull first.")
            lk = fresh.locks.get(k)
            if lk and lk.user_id != self.user.id:
                problems.append(f"{st.path}: {lk.user_name} just locked it.")
        if problems:
            raise CommitError(problems)

        files: list[CommitFile] = []
        for st in pre.selected:
            try:
                files.append(self._push_file(st))
            except CommitError:
                raise
            except PermissionError:
                raise CommitError(
                    [f"{st.path}: the file is in use. Close it (in Inventor or Explorer) and commit again."]
                ) from None
            except OSError as e:
                raise CommitError([f"{st.path}: copy failed ({e}). Nothing was recorded. Commit again."]) from None

        commit = Commit(
            id=uuid.uuid4().hex[:12],
            parent=fresh.latest.id if fresh.latest else None,
            author_id=self.user.id,
            author_name=self.user.name,
            timestamp=self._next_timestamp(fresh.latest),
            message=message,
            files=files,
            machine=self.machine,
        )
        self.backend.write_commit(commit)

        for f in files:
            self.state.set_base(f.path, f.hash, commit.id)
        self.state.save()

        if not keep_locks:
            for st in pre.selected:
                self.backend.delete_lock(Lock(st.path, self.user.id, self.user.name, ""))
        return CommitResult(commit, [str(w) for w in pre.warnings])

    @staticmethod
    def _next_timestamp(latest: Commit | None) -> str:
        """Now, but always later than the newest commit, even if this PC's clock is behind."""
        ts = now_iso()
        if latest and ts <= latest.timestamp:
            bumped = parse_iso(latest.timestamp) + timedelta(milliseconds=1)
            ts = bumped.strftime("%Y-%m-%dT%H:%M:%S.%f")[:-3] + "Z"
        return ts

    def _push_file(self, st: FileStatus) -> CommitFile:
        remote_now = self.backend.file_hash(st.path)
        expected = st.base_hash  # equals the remote head (checked by the caller)
        if remote_now not in (expected, st.local_hash):
            if expected is None:
                raise CommitError(
                    [
                        f"{st.path}: a file that CADSync doesn't track already exists at this "
                        "path on the remote. Rename your file, or remove the remote one."
                    ]
                )
            raise CommitError([f"{st.path}: {NOT_SYNCED_MSG}"])

        # Archive the version being replaced so it can be restored later.
        # (If remote_now == local hash, a previous attempt already got this far.)
        if remote_now is not None and remote_now == expected:
            self.backend.archive_file(st.path, remote_now)

        if st.state == FileState.DELETED:
            if remote_now is not None:
                self.backend.delete_file(st.path)
            return CommitFile(st.path, Action.DELETED, None, expected, None)

        src = self.abspath(st.path)
        self.backend.upload_file(src, st.path)
        uploaded = self.backend.file_hash(st.path)
        if uploaded != st.local_hash:
            raise CommitError(
                [f"{st.path} changed while it was being committed (saved in Inventor?). Commit again."]
            )
        return CommitFile(
            st.path,
            Action.ADDED if expected is None else Action.MODIFIED,
            st.local_hash,
            expected,
            src.stat().st_size,
        )

    # -- history -------------------------------------------------------------

    def history(self) -> list[Commit]:
        """All commits, newest first."""
        return list(reversed(self.backend.list_commits()))

    def find_commit(self, id_prefix: str, commits: Sequence[Commit] | None = None) -> Commit:
        commits = commits if commits is not None else self.backend.list_commits()
        hits = [c for c in commits if c.id.startswith(id_prefix.strip())]
        if not hits:
            raise CADSyncError(f"No commit with id {id_prefix!r}")
        if len(hits) > 1:
            raise CADSyncError(f"Commit id {id_prefix!r} is ambiguous; type more characters")
        return hits[0]

    def file_history(self, path: str | Path) -> list[tuple[Commit, CommitFile]]:
        """Every commit that touched this file, newest first."""
        k = path_key(self.relpath(path))
        out = []
        for c in self.history():
            for f in c.files:
                if path_key(f.path) == k:
                    out.append((c, f))
        return out

    def version_hash(self, path: str | Path, commit_id: str, before: bool = False) -> str:
        """The file's SHA-256 right after (or, with `before`, right before) a commit."""
        commits = self.backend.list_commits()
        target = self.find_commit(commit_id, commits)
        idx = commits.index(target)
        upto = commits[: idx if before else idx + 1]
        entry = compute_head(upto).get(path_key(self.relpath(path)))
        if entry is None:
            when = "before" if before else "after"
            raise CADSyncError(f"{self.relpath(path)} did not exist {when} commit {target.id}")
        return entry.hash

    def export_version(
        self, path: str | Path, commit_id: str, dest: Path | str, before: bool = False
    ) -> Path:
        """Save a copy of an old version anywhere (e.g. to open it side by side)."""
        rel = self.relpath(path)
        h = self.version_hash(rel, commit_id, before)
        dest = Path(dest)

        def fetch(tmp: Path) -> None:
            if self.backend.has_version(h):
                self.backend.download_version(h, tmp)
            elif self.backend.file_hash(rel) == h:
                self.backend.download_file(rel, tmp)
            else:
                raise CADSyncError(f"Version {h[:12]} of {rel} is missing from the archive.")

        self._fetch_into(dest, h, fetch)
        self.state.save_cache()
        return dest

    def restore(self, path: str | Path, commit_id: str, before: bool = False) -> OperationResult:
        """Put an old version into the local folder. Commit it to make it the latest version."""
        res = OperationResult()
        rel = self.relpath(path)
        dest = self.abspath(rel)
        h = self.version_hash(rel, commit_id, before)
        if dest.exists() and self.state.hash_file(rel, dest) == h:
            res.skipped[rel] = "your local file is already that version"
            return res
        try:
            if dest.exists():
                res.backups.append(str(self._backup(rel, self._stamp())))
            self.export_version(rel, commit_id, dest, before)
        except PermissionError:
            res.errors[rel] = "the file is in use. Close it in Inventor and try again."
            return res
        res.done.append(rel)
        res.warnings.append(
            f"{rel} was restored in your local folder. It now shows as modified: "
            "lock it and commit it to make it the latest version for everyone."
        )
        return res
