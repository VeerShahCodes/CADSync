"""The local `.cadsync/` folder inside each person's working copy."""

from __future__ import annotations

import json
from dataclasses import dataclass
from pathlib import Path

from .fsutil import atomic_write_json, read_json, set_hidden, sha256_file
from .models import FORMAT_VERSION, normalize_relpath, path_key

LOCAL_DIR = ".cadsync"


@dataclass
class BaseEntry:
    path: str
    hash: str
    commit: str | None


class LocalState:
    """Remembers, per file, the version this person last pulled or committed (the "base")."""

    def __init__(self, root: Path):
        self.root = Path(root)
        self.dir = self.root / LOCAL_DIR
        self.state_file = self.dir / "state.json"
        self.cache_file = self.dir / "hashcache.json"
        self.remote: str = ""
        self.base: dict[str, BaseEntry] = {}  # path_key -> entry
        self._hash_cache: dict[str, list] = {}  # relpath -> [size, mtime_ns, sha256]
        self._cache_dirty = False
        self._load()

    # -- persistence ---------------------------------------------------------

    def _load(self) -> None:
        if self.state_file.exists():
            data = read_json(self.state_file)
            self.remote = data.get("remote", "")
            for p, e in data.get("base", {}).items():
                p = normalize_relpath(p)
                self.base[path_key(p)] = BaseEntry(p, e["hash"], e.get("commit"))
        if self.cache_file.exists():
            try:
                self._hash_cache = read_json(self.cache_file)
            except (json.JSONDecodeError, OSError):
                self._hash_cache = {}  # it's only a cache

    def save(self) -> None:
        self._ensure_dir()
        atomic_write_json(
            self.state_file,
            {
                "format_version": FORMAT_VERSION,
                "remote": self.remote,
                "base": {
                    e.path: {"hash": e.hash, "commit": e.commit}
                    for e in sorted(self.base.values(), key=lambda e: e.path.casefold())
                },
            },
        )
        self.save_cache()

    def save_cache(self) -> None:
        if self._cache_dirty:
            self._ensure_dir()
            atomic_write_json(self.cache_file, self._hash_cache)
            self._cache_dirty = False

    def _ensure_dir(self) -> None:
        if not self.dir.exists():
            self.dir.mkdir(parents=True)
            set_hidden(self.dir)

    # -- base ----------------------------------------------------------------

    def get_base(self, path: str) -> BaseEntry | None:
        return self.base.get(path_key(path))

    def set_base(self, path: str, hash: str | None, commit: str | None) -> None:
        if hash is None:
            self.base.pop(path_key(path), None)
        else:
            self.base[path_key(path)] = BaseEntry(normalize_relpath(path), hash, commit)

    # -- hash cache ------------------------------------------------------------

    def hash_file(self, relpath: str, abspath: Path) -> str:
        """SHA-256 of a local file. Re-uses the cached hash if size and mtime are unchanged."""
        st = abspath.stat()
        cached = self._hash_cache.get(relpath)
        if cached and cached[0] == st.st_size and cached[1] == st.st_mtime_ns:
            return cached[2]
        h = sha256_file(abspath)
        self._hash_cache[relpath] = [st.st_size, st.st_mtime_ns, h]
        self._cache_dirty = True
        return h

    def remember_hash(self, relpath: str, abspath: Path, sha256: str) -> None:
        """Record the hash of a file CADSync just wrote, so it isn't re-hashed."""
        st = abspath.stat()
        self._hash_cache[relpath] = [st.st_size, st.st_mtime_ns, sha256]
        self._cache_dirty = True

    def prune_cache(self, existing: set[str]) -> None:
        stale = [p for p in self._hash_cache if p not in existing]
        for p in stale:
            del self._hash_cache[p]
        if stale:
            self._cache_dirty = True
