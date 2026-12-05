"""Shared fixtures: a fake "Google Drive" remote folder and two teammates."""

from __future__ import annotations

from pathlib import Path

import pytest

from cadsync.backend import FolderBackend
from cadsync.models import User
from cadsync.repo import Repository, init_remote

ALICE = User("a" * 32, "Alice")
BOB = User("b" * 32, "Bob")


def write(repo_or_root, rel: str, content: str | bytes) -> Path:
    root = repo_or_root.root if isinstance(repo_or_root, Repository) else Path(repo_or_root)
    p = root / rel
    p.parent.mkdir(parents=True, exist_ok=True)
    data = content.encode() if isinstance(content, str) else content
    p.write_bytes(data)
    return p


def read(repo: Repository, rel: str) -> str:
    return (repo.root / rel).read_text()


def states(repo: Repository) -> dict[str, str]:
    return {s.path: s.state.value for s in repo.status()}


@pytest.fixture(autouse=True)
def _isolated_config(tmp_path, monkeypatch):
    """Never touch the real %APPDATA%\\CADSync during tests."""
    monkeypatch.setenv("CADSYNC_HOME", str(tmp_path / "config"))


@pytest.fixture
def remote_dir(tmp_path) -> Path:
    d = tmp_path / "drive" / "TeamCAD"
    d.mkdir(parents=True)
    init_remote(FolderBackend(d), ALICE, "Test Robot", import_existing=False)
    return d


def make_repo(tmp_path: Path, remote_dir: Path, user: User) -> Repository:
    local = tmp_path / f"local_{user.name.lower()}"
    local.mkdir(exist_ok=True)
    return Repository(local, FolderBackend(remote_dir), user, machine=f"{user.name}-PC")


@pytest.fixture
def alice(tmp_path, remote_dir) -> Repository:
    return make_repo(tmp_path, remote_dir, ALICE)


@pytest.fixture
def bob(tmp_path, remote_dir) -> Repository:
    return make_repo(tmp_path, remote_dir, BOB)
