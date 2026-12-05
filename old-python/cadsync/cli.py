"""Command-line interface. Run `cadsync --help` (or `python -m cadsync --help`)."""

from __future__ import annotations

import argparse
import json
import sys
from pathlib import Path

from . import __version__
from .backend import FolderBackend, RemoteError
from .config import AppConfig, ProjectConfig, load_config, open_repository
from .fsutil import format_local_time
from .models import Action, FileState, OperationResult
from .repo import CADSyncError, CommitError, Repository, init_remote

_STATE_MARK = {
    FileState.UP_TO_DATE: " ",
    FileState.MODIFIED: "M",
    FileState.NEW: "A",
    FileState.DELETED: "D",
    FileState.OUT_OF_DATE: "↓",
    FileState.CONFLICT: "!",
}
_ACTION_MARK = {Action.ADDED: "A", Action.MODIFIED: "M", Action.DELETED: "D"}


class UsageError(Exception):
    pass


# -- helpers ------------------------------------------------------------------


def _require_name(cfg: AppConfig) -> None:
    if not cfg.display_name:
        raise UsageError('Set your display name first:  cadsync set-name "Your Name"')


def _project(cfg: AppConfig, name: str | None) -> ProjectConfig:
    if name:
        p = cfg.find_project(name)
        if not p:
            raise UsageError(f"No project named {name!r}. See `cadsync projects`.")
        return p
    p = cfg.project_for_path(Path.cwd())
    if p:
        return p
    if cfg.last_project and cfg.find_project(cfg.last_project):
        return cfg.find_project(cfg.last_project)  # type: ignore[return-value]
    if len(cfg.projects) == 1:
        return cfg.projects[0]
    if not cfg.projects:
        raise UsageError("No projects yet. Add one with `cadsync add-project`.")
    raise UsageError("Several projects are configured; choose one with -p NAME.")


def _repo(cfg: AppConfig, args: argparse.Namespace) -> Repository:
    _require_name(cfg)
    return open_repository(_project(cfg, args.project), cfg)


def _print_result(res: OperationResult) -> int:
    for line in res.summary_lines():
        print(line)
    if not (res.done or res.skipped or res.errors or res.warnings):
        print("Nothing to do.")
    return 0 if res.ok else 1


def _confirm(prompt: str) -> bool:
    if not sys.stdin.isatty():
        return False
    return input(f"{prompt} [y/N] ").strip().lower() in ("y", "yes")


# -- commands -----------------------------------------------------------------


def cmd_whoami(cfg: AppConfig, args) -> int:
    print(f"{cfg.display_name or '(no name set)'}  [user id {cfg.user_id}]")
    print(f"config: {cfg.path}")
    return 0


def cmd_set_name(cfg: AppConfig, args) -> int:
    cfg.display_name = args.name.strip()
    if not cfg.display_name:
        raise UsageError("Name can't be empty.")
    cfg.save()
    print(f"Display name set to {cfg.display_name!r}.")
    return 0


def cmd_init_remote(cfg: AppConfig, args) -> int:
    _require_name(cfg)
    backend = FolderBackend(args.remote)
    if backend.is_initialized():
        print(f"{args.remote} is already a CADSync remote.")
        return 0
    commit = init_remote(backend, cfg.user, args.name or Path(args.remote).name, not args.no_import)
    print(f"Initialized CADSync remote in {args.remote}")
    if commit:
        print(f"Recorded {len(commit.files)} existing file(s) in commit {commit.id}.")
    return 0


def cmd_add_project(cfg: AppConfig, args) -> int:
    _require_name(cfg)
    local, remote = Path(args.local).resolve(), Path(args.remote)
    backend = FolderBackend(remote)
    if not backend.is_initialized():
        raise UsageError(f"{remote} is not a CADSync remote yet. Run `cadsync init-remote` first.")
    local.mkdir(parents=True, exist_ok=True)
    cfg.add_project(ProjectConfig(args.name, str(local), str(remote)))
    cfg.save()
    repo = Repository(local, backend, cfg.user)
    sts = repo.status()
    counts: dict[FileState, int] = {}
    for s in sts:
        counts[s.state] = counts.get(s.state, 0) + 1
    print(f"Linked project {args.name!r}: {local}  <->  {remote}")
    for state, n in sorted(counts.items(), key=lambda kv: kv[0].value):
        print(f"  {n:5d}  {state.label}")
    if counts.get(FileState.OUT_OF_DATE):
        print("Run `cadsync pull` to download files you don't have yet.")
    return 0


def cmd_projects(cfg: AppConfig, args) -> int:
    if not cfg.projects:
        print("No projects. Add one with `cadsync add-project`.")
    for p in cfg.projects:
        mark = "*" if p.name == cfg.last_project else " "
        print(f"{mark} {p.name}\n    local:  {p.local_path}\n    remote: {p.remote_path}")
    return 0


def cmd_remove_project(cfg: AppConfig, args) -> int:
    cfg.remove_project(args.name)
    cfg.save()
    print(f"Removed {args.name!r} from your project list (no files were deleted).")
    return 0


def cmd_status(cfg: AppConfig, args) -> int:
    repo = _repo(cfg, args)
    sts = repo.status(args.paths or None)
    if args.json:
        print(json.dumps([s.to_json() for s in sts], indent=2))
        return 0
    shown = [s for s in sts if args.all or s.state != FileState.UP_TO_DATE or s.lock]
    if not shown:
        print(f"Everything is up to date ({len(sts)} files).")
        return 0
    for s in shown:
        extra = []
        if s.lock:
            extra.append(s.lock_text())
        if s.unlocked_edit:
            extra.append("not locked by you!")
        if s.state in (FileState.OUT_OF_DATE, FileState.CONFLICT) and s.last_commit:
            extra.append(f"changed by {s.last_commit.author_name}")
        tail = f"   ({'; '.join(extra)})" if extra else ""
        print(f" {_STATE_MARK[s.state]}  {s.path:<60} {s.describe()}{tail}")
    print("\nM modified  A new  D deleted  ↓ out of date (pull)  ! conflict")
    return 0


def cmd_pull(cfg: AppConfig, args) -> int:
    repo = _repo(cfg, args)
    resolutions = {p: "theirs" for p in args.theirs} | {p: "mine" for p in args.mine}
    return _print_result(repo.pull(args.paths or None, resolutions))


def cmd_lock(cfg: AppConfig, args) -> int:
    return _print_result(_repo(cfg, args).lock(args.paths, note=args.note or ""))


def cmd_unlock(cfg: AppConfig, args) -> int:
    return _print_result(_repo(cfg, args).unlock(args.paths, force=args.force))


def cmd_locks(cfg: AppConfig, args) -> int:
    repo = _repo(cfg, args)
    locks = sorted(repo.snapshot().locks.values(), key=lambda lk: lk.path.casefold())
    if not locks:
        print("No files are locked.")
    for lk in locks:
        who = "you" if lk.user_id == cfg.user_id else lk.user_name
        note = f"  \"{lk.note}\"" if lk.note else ""
        print(f"{lk.path:<60} {who:<20} since {format_local_time(lk.locked_at)}{note}")
    return 0


def cmd_commit(cfg: AppConfig, args) -> int:
    repo = _repo(cfg, args)
    if args.all:
        paths = [s.path for s in repo.status() if s.has_local_changes]
    else:
        paths = args.paths
    if not paths:
        raise UsageError("Name the files to commit, or use --all.")
    pre = repo.preflight_commit(paths)
    if pre.blocking:
        raise CommitError(pre.blocking)
    print("Committing:")
    for s in pre.selected:
        print(f"  {_STATE_MARK[s.state]}  {s.path}")
    if pre.warnings:
        print("Warnings:")
        for w in pre.warnings:
            print(f"  ! {w}")
        if not args.yes and not _confirm("Commit anyway?"):
            print("Cancelled. (Use --yes to skip this question.)")
            return 1
    result = repo.commit([s.path for s in pre.selected], args.message, keep_locks=args.keep_locks)
    print(f"Committed {result.commit.id}: {result.commit.summary}")
    return 0


def cmd_log(cfg: AppConfig, args) -> int:
    repo = _repo(cfg, args)
    if args.file:
        entries = repo.file_history(args.file)
        if not entries:
            print("No history for that file.")
        for c, f in entries[: args.n]:
            print(
                f"{c.id}  {format_local_time(c.timestamp)}  {c.author_name:<16} "
                f"{f.action.value:<8} {c.summary}"
            )
        return 0
    for c in repo.history()[: args.n]:
        print(f"commit {c.id}\n{c.author_name}  ·  {format_local_time(c.timestamp)}")
        print(f"    {c.message.strip()}" if c.message.strip() else "")
        for f in c.files[:10]:
            print(f"      {_ACTION_MARK[f.action]} {f.path}")
        if len(c.files) > 10:
            print(f"      ... and {len(c.files) - 10} more")
        print()
    return 0


def cmd_show(cfg: AppConfig, args) -> int:
    repo = _repo(cfg, args)
    c = repo.find_commit(args.commit)
    print(f"commit {c.id}  (parent {c.parent or '-'})")
    print(f"Author: {c.author_name} on {c.machine or '?'}")
    print(f"Date:   {format_local_time(c.timestamp)}\n")
    print("\n".join(f"    {line}" for line in c.message.splitlines()))
    print()
    for f in c.files:
        print(f"  {_ACTION_MARK[f.action]} {f.path}")
    return 0


def cmd_restore(cfg: AppConfig, args) -> int:
    return _print_result(_repo(cfg, args).restore(args.path, args.commit, before=args.before))


def cmd_export(cfg: AppConfig, args) -> int:
    dest = _repo(cfg, args).export_version(args.path, args.commit, args.dest, before=args.before)
    print(f"Saved to {dest}")
    return 0


def cmd_gui(cfg: AppConfig, args) -> int:
    from .gui.app import main as gui_main

    return gui_main()


# -- parser -------------------------------------------------------------------


def build_parser() -> argparse.ArgumentParser:
    ap = argparse.ArgumentParser(
        prog="cadsync", description="Lock-based version control for Inventor files."
    )
    ap.add_argument("--version", action="version", version=f"CADSync {__version__}")
    ap.add_argument("-p", "--project", help="project name (default: the one you're inside of)")
    sub = ap.add_subparsers(dest="command", required=True)

    def add(name: str, fn, help: str) -> argparse.ArgumentParser:
        sp = sub.add_parser(name, help=help, description=help)
        sp.set_defaults(func=fn)
        return sp

    add("whoami", cmd_whoami, "show your display name")
    sp = add("set-name", cmd_set_name, "set your display name")
    sp.add_argument("name")

    sp = add("init-remote", cmd_init_remote, "turn a (Google Drive) folder into a CADSync remote")
    sp.add_argument("remote")
    sp.add_argument("--name", help="project name (default: folder name)")
    sp.add_argument("--no-import", action="store_true", help="don't record existing files")

    sp = add("add-project", cmd_add_project, "link a local folder to a remote")
    sp.add_argument("name")
    sp.add_argument("--local", required=True, help="your local Inventor project folder")
    sp.add_argument("--remote", required=True, help="the shared Google Drive folder")

    add("projects", cmd_projects, "list your projects")
    sp = add("remove-project", cmd_remove_project, "forget a project (deletes no files)")
    sp.add_argument("name")

    sp = add("status", cmd_status, "show changed, out-of-date and locked files")
    sp.add_argument("paths", nargs="*")
    sp.add_argument("--all", action="store_true", help="include up-to-date files")
    sp.add_argument("--json", action="store_true", help="machine-readable output")

    sp = add("pull", cmd_pull, "download newer versions from the remote")
    sp.add_argument("paths", nargs="*")
    sp.add_argument("--theirs", action="append", default=[], metavar="PATH",
                    help="for a conflict: back up your copy and take the remote version")
    sp.add_argument("--mine", action="append", default=[], metavar="PATH",
                    help="for a conflict: keep your copy (commit it afterwards)")

    sp = add("lock", cmd_lock, "check files out so nobody else edits them")
    sp.add_argument("paths", nargs="+")
    sp.add_argument("--note", help="what you're working on")

    sp = add("unlock", cmd_unlock, "release locks")
    sp.add_argument("paths", nargs="+")
    sp.add_argument("--force", action="store_true", help="also break other people's locks")

    add("locks", cmd_locks, "list all locked files")

    sp = add("commit", cmd_commit, "upload changed files with a message")
    sp.add_argument("paths", nargs="*")
    sp.add_argument("-m", "--message", required=True)
    sp.add_argument("--all", action="store_true", help="commit every local change")
    sp.add_argument("--keep-locks", action="store_true", help="keep files checked out")
    sp.add_argument("-y", "--yes", action="store_true", help="don't ask about warnings")

    sp = add("log", cmd_log, "show commit history")
    sp.add_argument("-n", type=int, default=20, help="number of commits (default 20)")
    sp.add_argument("--file", help="history of one file")

    sp = add("show", cmd_show, "show one commit")
    sp.add_argument("commit")

    sp = add("restore", cmd_restore, "put an old version of a file into your local folder")
    sp.add_argument("path")
    sp.add_argument("commit")
    sp.add_argument("--before", action="store_true", help="the version just before that commit")

    sp = add("export", cmd_export, "save a copy of an old version somewhere else")
    sp.add_argument("path")
    sp.add_argument("commit")
    sp.add_argument("dest")
    sp.add_argument("--before", action="store_true")

    add("gui", cmd_gui, "open the desktop app")
    return ap


def main(argv: list[str] | None = None, cfg: AppConfig | None = None) -> int:
    for stream in (sys.stdout, sys.stderr):
        try:
            stream.reconfigure(errors="replace")  # type: ignore[union-attr]
        except AttributeError:
            pass
    args = build_parser().parse_args(argv)
    cfg = cfg or load_config()
    try:
        return args.func(cfg, args)
    except CommitError as e:
        print("Can't commit:", file=sys.stderr)
        for p in e.problems:
            print(f"  ✗ {p}", file=sys.stderr)
        return 1
    except (CADSyncError, RemoteError, UsageError) as e:
        print(f"Error: {e}", file=sys.stderr)
        return 1


if __name__ == "__main__":
    raise SystemExit(main())
