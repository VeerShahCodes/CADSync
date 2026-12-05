# CADSync design

CADSync is version control for Autodesk Inventor files, built for an FRC team.
It works like a simple, lock-based GitHub, and it uses a Google Drive folder as
the shared "remote".

## Core ideas

| Concept | Meaning |
|---|---|
| **Remote** | The shared folder, for example `G:\Shared drives\Robotics\TeamCAD`. It is the source of truth. In v1 it is a normal folder that Google Drive for Desktop keeps in sync. |
| **Local folder** | Each person's working copy (their Inventor project folder). It holds their uncommitted changes. |
| **Base** | For every file, the version this person last pulled or committed. It is stored locally. Comparing local, base and remote is how CADSync tells "I changed it" apart from "someone else changed it". |
| **Lock** | Check-out. Inventor files can't be merged, so only the person who holds the lock should edit a file. |
| **Commit** | A set of file changes with an author, a time and a message. Commits are never edited or deleted. |

## Project structure

```
CADSync/
├── pyproject.toml            Packaging: `cadsync` CLI + `cadsync-gui` entry points
├── README.md                 Setup guide for teammates
├── docs/DESIGN.md            This file
├── cadsync/
│   ├── __init__.py
│   ├── __main__.py           `python -m cadsync ...` runs the CLI
│   ├── models.py             Dataclasses + JSON (de)serialisation: Commit, Lock, FileStatus...
│   ├── fsutil.py             SHA-256, atomic JSON writes, atomic copies, retries, folder walking
│   ├── ignore.py             Which files are ignored (OldVersions, ~ files, .lck, .cadsyncignore)
│   ├── localstate.py         The local `.cadsync/` folder: base versions + hash cache
│   ├── checks.py             Pre-commit check hooks (later: assembly dependency check)
│   ├── repo.py               THE CORE: status, pull, lock, unlock, commit, history, restore
│   ├── config.py             Per-user config (display name, projects) in %APPDATA%\CADSync
│   ├── cli.py                Command-line interface (argparse)
│   ├── backend/
│   │   ├── base.py           RemoteBackend abstract class (the swap point for a Drive API backend)
│   │   └── folder.py         FolderBackend: a synced folder used as the remote
│   └── gui/                  PySide6 desktop app (uses only repo.py's public API)
│       ├── app.py            Entry point, first-run name prompt
│       ├── main_window.py    Files tab + History tab + toolbar
│       ├── dialogs.py        Commit, conflict, project, file-history dialogs
│       └── tasks.py          Runs slow operations off the UI thread
└── tests/                    pytest tests that use a temporary fake remote folder
```

The GUI and CLI are thin layers over `cadsync.repo.Repository`. `Repository`
reaches the remote only through `RemoteBackend`. A future `GoogleDriveApiBackend`
would implement the same ~15 methods, and nothing else would need to change.

## Why one file per commit (not one big `commits.json`)

Google Drive for Desktop gives no atomic cross-machine writes. If Alice and Bob
both rewrite `commits.json` within the sync delay, Drive keeps one of the two and
renames the other to `commits (1).json`, so a commit is silently lost. CADSync
never has two people write the same file:

* every commit is its own immutable file, `commits/<timestamp>_<id>.json`, and
* every lock is its own file, `locks/<pathkey>__<userid>.json`, named after
  both the path and the user.

Reading "the commit log" means reading every file in `commits/` and sorting by
`(timestamp, id)`. Commit files never change, so they're cached in memory. If
Drive does make a conflict copy (`... (1).json`), duplicate ids are de-duplicated.

Every write is still atomic on the local disk: CADSync writes
`~cadsync-<random>.tmp` and then renames it over the target, so Drive never
uploads a half-written file. Before writing, CADSync re-reads the remote state
(head and locks) and aborts if something changed underneath it.

## Remote layout

```
<remote>/                       The team's files, exactly as Inventor expects them
├── Robot2027.ipj
├── Drivetrain/Drivetrain.iam
├── Drivetrain/Parts/Bracket.ipt
├── .cadsyncignore              (optional) extra ignore patterns, one per line
└── .cadsync/                   (hidden)
    ├── remote.json
    ├── commits/
    │   ├── 20261202T150405123Z_a1b2c3d4e5f6.json
    │   └── ...
    ├── locks/
    │   └── 3f9a0c2e7b1d4e55__9c1e...json
    └── versions/
        └── ab/
            └── ab34...ef       Content-addressed archive: file name = SHA-256 of contents
```

The remote's working files are always the latest committed versions, so anyone
who opens the Drive folder directly still sees a normal, working Inventor project.

### `remote.json`

```json
{
  "format_version": 1,
  "project_name": "Robot 2027",
  "created_at": "2026-12-02T15:04:05.123Z",
  "created_by": "Alex Chen"
}
```

### `commits/<timestamp>_<id>.json`

```json
{
  "format_version": 1,
  "id": "a1b2c3d4e5f6",
  "parent": "0f9e8d7c6b5a",
  "author_id": "9c1e4b6a2f8d4e0b9a7c3d5e1f2a4b6c",
  "author_name": "Alex Chen",
  "machine": "SHOP-LAPTOP-3",
  "timestamp": "2026-12-02T15:04:05.123Z",
  "message": "Widen intake bracket to fit new roller",
  "files": [
    {
      "path": "Intake/Parts/Bracket.ipt",
      "action": "modified",
      "hash": "ab34...ef",
      "previous_hash": "77c1...02",
      "size": 482304
    },
    {
      "path": "Intake/Parts/Spacer.ipt",
      "action": "added",
      "hash": "1d2e...9a",
      "previous_hash": null,
      "size": 90112
    },
    {
      "path": "Intake/Parts/OldSpacer.ipt",
      "action": "deleted",
      "hash": null,
      "previous_hash": "5b6c...11",
      "size": null
    }
  ]
}
```

* `id`: 12 random hex characters. The CLI accepts any unique prefix.
* `parent`: the newest commit the author had seen. It's for information only;
  the order of the log is `(timestamp, id)`.
* `timestamp`: UTC, ISO-8601, millisecond precision.
* `path`: relative to the project root, always with `/` separators. Paths are
  compared case-insensitively, as Windows does.
* `hash`: SHA-256 (hex) of the new contents, or `null` when deleted.
* `previous_hash`: what the file was before this commit. Its contents are in `versions/`.

The **head** (latest state of every file) is computed by replaying all commits
in order: `added`/`modified` set `path → hash`, and `deleted` removes the path.

### `locks/<pathkey>__<userid>.json`

`pathkey` is the first 16 hex characters of SHA-1(lower-cased path). It's only
a safe file name, because the real path is inside the file.

```json
{
  "format_version": 1,
  "path": "Intake/Parts/Bracket.ipt",
  "user_id": "9c1e4b6a2f8d4e0b9a7c3d5e1f2a4b6c",
  "user_name": "Alex Chen",
  "machine": "SHOP-LAPTOP-3",
  "locked_at": "2026-12-02T14:58:00.004Z",
  "note": "Resizing for new roller"
}
```

**Race handling:** if two people lock the same file before Drive syncs, two lock
files exist (different names, so neither is lost). The **earliest `locked_at`
wins** (ties are broken by `user_id`). After writing its lock file, CADSync
re-reads the locks folder. If it lost, it deletes its own lock file and reports
"locked by X". Every machine applies the same rule, so they all agree once
Drive syncs.

### `versions/<first 2 hex>/<sha256>`

Before a commit overwrites or deletes a remote file, the old contents are copied
here (unless that hash is already archived). The current version of every file
is the working file itself, so every version in history is either in
`versions/` or is the current remote file. Identical contents are stored only
once.

## Local layout

```
<local project folder>/
├── (your Inventor files)
└── .cadsync/
    ├── state.json            Base versions (what you last pulled or committed)
    ├── hashcache.json        size+mtime → sha256, so status doesn't re-hash unchanged files
    └── backups/<time>/...    Copies of local files CADSync replaced (pull "take theirs", restore)
```

### `state.json`

```json
{
  "format_version": 1,
  "remote": "G:\\Shared drives\\Robotics\\TeamCAD",
  "base": {
    "Intake/Parts/Bracket.ipt": { "hash": "ab34...ef", "commit": "a1b2c3d4e5f6" }
  }
}
```

### Per-user config: `%APPDATA%\CADSync\config.json`

```json
{
  "format_version": 1,
  "user_id": "9c1e4b6a2f8d4e0b9a7c3d5e1f2a4b6c",
  "display_name": "Alex Chen",
  "projects": [
    {
      "name": "Robot 2027",
      "local_path": "C:\\Users\\alex\\Documents\\Robot2027",
      "remote_path": "G:\\Shared drives\\Robotics\\TeamCAD"
    }
  ],
  "last_project": "Robot 2027"
}
```

`user_id` is generated once per person per computer, so two people who both pick
the display name "Alex" are still told apart.

## Status rules

For each file, with **L** = local hash, **B** = base hash and **R** = remote head
hash (each may be "missing"):

| Condition | Status |
|---|---|
| L = B = R | Up to date |
| L ≠ B, R = B | Modified locally (or **New** if B missing, **Deleted** if L missing) |
| L = B, R ≠ B | **Out of date**: someone committed a newer version (or added or deleted it) |
| L ≠ B, R ≠ B, L = R | Up to date: both sides made the same change, so B is updated quietly |
| L ≠ B, R ≠ B, L ≠ R | **Conflict**: you and someone else both changed it |

Lock information is added on top: *locked by you*, *locked by someone else*, and
an **unlocked edit** warning for files you modified without holding the lock.

## Operations

* **Pull**: for *out of date* files, copies the remote version into the local
  folder. The copy goes to a temporary file, its SHA-256 is checked against the
  commit log, and then it's renamed into place. If the hash doesn't match,
  Google Drive hasn't finished syncing yet, so the file is skipped with a
  message. *Conflicts* are skipped unless the user chooses **take theirs** (the
  local copy is backed up to `.cadsync/backups/` first) or **keep mine** (the
  remote version becomes the base, so the local file becomes a normal
  modification that can be committed).
* **Lock / unlock**: see the race handling above. Locking a file that is out of
  date warns you to pull first. Unlocking someone else's lock needs `force`.
* **Commit**:
  1. Preflight. The files must have local changes, can't be out of date or in
     conflict, and can't be locked by someone else. Pre-commit checks run (the
     unlocked-edit warning today, the assembly dependency check later).
  2. Re-read the remote head and locks, and abort if anything changed.
  3. For each file, check that the remote working file still matches the head.
     Archive it to `versions/`, then copy the new file in atomically (or delete
     it), and verify the hash.
  4. Write the commit file, update the local base, and release the locks.

  If CADSync stops halfway through, the commit file was never written, so
  nobody sees a partial commit. Retrying the commit finishes the job.
* **History / restore**: restoring copies an old version into your local folder
  (backing up the current file), where it appears as *modified*. You then commit
  it like any other change, so history only moves forward.

## Later features this design leaves room for

* **Assembly dependency check**: add a function to `checks.DEFAULT_CHECKS`. It
  receives the files being committed and the full status, so it can warn when an
  `.iam` references parts that are *new*/*modified* but not selected.
* **Thumbnails**: Inventor files are OLE compound documents with an embedded
  preview. A `thumbnails.py` could extract them by hash into
  `.cadsync/thumbs/<hash>.png`.
* **Google Drive API backend**: implement `RemoteBackend` with Drive file ids.
  The one-file-per-commit/lock layout fits the API directly.
* **Inventor add-in**: it can call the CLI (`cadsync lock <file>`,
  `cadsync status --json`) or import `cadsync.repo`.
