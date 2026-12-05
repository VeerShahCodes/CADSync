"""Decides which files CADSync ignores.

Inventor creates backups and temporary files that must never be committed:
  * `OldVersions/` folders (Inventor's automatic backups, e.g. Bracket.0003.ipt)
  * `~`-prefixed temp files and `.lck` lock files
Extra team-wide patterns can go in a `.cadsyncignore` file at the remote root.
"""

from __future__ import annotations

import fnmatch
from collections.abc import Iterable

# Folder names (any depth, case-insensitive) whose contents are ignored.
DEFAULT_IGNORED_DIRS = {
    "oldversions",
    ".cadsync",
    "_v",  # Autodesk Vault metadata
    "$recycle.bin",
    ".tmp.drivedownload",
    ".tmp.driveupload",
    "__pycache__",
    ".git",
}

# File-name patterns (case-insensitive).
DEFAULT_IGNORED_FILES = [
    "~*",  # Inventor/Office temp files, and CADSync's own temp files
    "*.lck",
    "*.bak",
    "*.tmp",
    "*.dwl",
    "*.dwl2",
    ".cadsyncignore",
    "desktop.ini",
    "thumbs.db",
    ".ds_store",
    "*.gdoc",  # Google Docs shortcuts
    "*.gsheet",
    "*.gslides",
]


class IgnoreRules:
    """Matches relative posix paths against the default and team patterns.

    Pattern syntax (for `.cadsyncignore`), one per line, `#` for comments:
      * `name/`       ignore any folder called `name`
      * `*.stp`       ignore matching file names anywhere
      * `Archive/*`   a pattern containing `/` matches the whole relative path
    """

    def __init__(self, extra_patterns: Iterable[str] = ()):
        self.dir_names = set(DEFAULT_IGNORED_DIRS)
        self.dir_patterns: list[str] = []
        self.file_patterns = [p.casefold() for p in DEFAULT_IGNORED_FILES]
        self.path_patterns: list[str] = []
        for raw in extra_patterns:
            p = raw.strip().replace("\\", "/")
            if not p or p.startswith("#"):
                continue
            p = p.casefold().lstrip("/")
            if p.endswith("/"):
                name = p.rstrip("/")
                if "/" in name:
                    self.path_patterns.append(name)
                    self.path_patterns.append(name + "/*")
                elif any(c in name for c in "*?["):
                    self.dir_patterns.append(name)
                else:
                    self.dir_names.add(name)
            elif "/" in p:
                self.path_patterns.append(p)
            else:
                self.file_patterns.append(p)

    @classmethod
    def from_text(cls, text: str) -> IgnoreRules:
        return cls(text.splitlines())

    def is_ignored(self, relpath: str) -> bool:
        """`relpath` is relative, uses '/', and ends with '/' for folders."""
        is_dir = relpath.endswith("/")
        p = relpath.replace("\\", "/").strip("/").casefold()
        if not p:
            return False
        parts = p.split("/")
        dir_parts = parts if is_dir else parts[:-1]
        for d in dir_parts:
            if d in self.dir_names or any(fnmatch.fnmatchcase(d, pat) for pat in self.dir_patterns):
                return True
        for pat in self.path_patterns:
            if fnmatch.fnmatchcase(p, pat):
                return True
        if is_dir:
            return False
        name = parts[-1]
        return any(fnmatch.fnmatchcase(name, pat) for pat in self.file_patterns)
