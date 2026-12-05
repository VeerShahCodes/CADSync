"""Per-user settings: display name and the list of linked projects.

Stored in %APPDATA%\\CADSync\\config.json (override with the CADSYNC_HOME
environment variable, which the tests use).
"""

from __future__ import annotations

import os
import uuid
from dataclasses import dataclass, field
from pathlib import Path

from .backend.folder import FolderBackend
from .fsutil import atomic_write_json, read_json
from .models import FORMAT_VERSION, User


def config_dir() -> Path:
    if os.environ.get("CADSYNC_HOME"):
        return Path(os.environ["CADSYNC_HOME"])
    if os.environ.get("APPDATA"):
        return Path(os.environ["APPDATA"]) / "CADSync"
    return Path.home() / ".config" / "cadsync"


@dataclass
class ProjectConfig:
    name: str
    local_path: str
    remote_path: str


@dataclass
class AppConfig:
    user_id: str = field(default_factory=lambda: uuid.uuid4().hex)
    display_name: str = ""
    projects: list[ProjectConfig] = field(default_factory=list)
    last_project: str = ""
    path: Path = field(default_factory=lambda: config_dir() / "config.json")

    @property
    def user(self) -> User:
        return User(self.user_id, self.display_name or "Unknown")

    def find_project(self, name: str) -> ProjectConfig | None:
        for p in self.projects:
            if p.name.casefold() == name.casefold():
                return p
        return None

    def project_for_path(self, path: Path) -> ProjectConfig | None:
        """The project whose local folder contains `path` (e.g. the current directory)."""
        path = path.resolve()
        for p in self.projects:
            root = Path(p.local_path).resolve()
            if path == root or root in path.parents:
                return p
        return None

    def add_project(self, project: ProjectConfig) -> None:
        self.projects = [p for p in self.projects if p.name.casefold() != project.name.casefold()]
        self.projects.append(project)
        self.last_project = project.name

    def remove_project(self, name: str) -> None:
        self.projects = [p for p in self.projects if p.name.casefold() != name.casefold()]

    def save(self) -> None:
        atomic_write_json(
            self.path,
            {
                "format_version": FORMAT_VERSION,
                "user_id": self.user_id,
                "display_name": self.display_name,
                "projects": [
                    {"name": p.name, "local_path": p.local_path, "remote_path": p.remote_path}
                    for p in self.projects
                ],
                "last_project": self.last_project,
            },
        )


def load_config(path: Path | None = None) -> AppConfig:
    path = path or config_dir() / "config.json"
    if not path.exists():
        cfg = AppConfig(path=path)
        return cfg
    data = read_json(path)
    return AppConfig(
        user_id=data.get("user_id") or uuid.uuid4().hex,
        display_name=data.get("display_name", ""),
        projects=[ProjectConfig(**p) for p in data.get("projects", [])],
        last_project=data.get("last_project", ""),
        path=path,
    )


def open_repository(project: ProjectConfig, cfg: AppConfig):
    """Build a Repository for a configured project (v1: folder backend)."""
    from .repo import Repository

    return Repository(project.local_path, FolderBackend(project.remote_path), cfg.user)
