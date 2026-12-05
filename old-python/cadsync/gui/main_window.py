"""Main window: a Files tab (status, lock, pull, commit) and a History tab."""

from __future__ import annotations

import os
import subprocess
from pathlib import Path

from PySide6.QtCore import Qt, QTimer
from PySide6.QtGui import QAction, QBrush, QColor, QFont, QKeySequence
from PySide6.QtWidgets import (
    QAbstractItemView,
    QComboBox,
    QFileDialog,
    QHBoxLayout,
    QHeaderView,
    QInputDialog,
    QLabel,
    QMainWindow,
    QMenu,
    QMessageBox,
    QPushButton,
    QSplitter,
    QTabWidget,
    QToolBar,
    QTreeWidget,
    QTreeWidgetItem,
    QTreeWidgetItemIterator,
    QVBoxLayout,
    QWidget,
)

from ..backend import FolderBackend, RemoteError
from ..config import AppConfig, ProjectConfig, open_repository
from ..fsutil import format_local_time, now_iso
from ..models import Action, Commit, FileState, FileStatus
from ..repo import CADSyncError, CommitError, Repository, init_remote
from .dialogs import (
    CommitDialog,
    ConflictDialog,
    FileHistoryDialog,
    NameDialog,
    ProjectDialog,
    show_result,
)
from .tasks import TaskRunner

STATE_COLORS = {
    FileState.MODIFIED: "#b35c00",
    FileState.NEW: "#1a7f37",
    FileState.DELETED: "#c62828",
    FileState.OUT_OF_DATE: "#1565c0",
    FileState.CONFLICT: "#c62828",
}
LOCKED_OTHER_COLOR = "#7b1fa2"
AUTO_REFRESH_MS = 60_000

FILTERS = [
    ("changes", "Changes, locks & updates"),
    ("mine", "My changes"),
    ("all", "All files"),
]


class MainWindow(QMainWindow):
    def __init__(self, cfg: AppConfig):
        super().__init__()
        self.cfg = cfg
        self.repo: Repository | None = None
        self.statuses: list[FileStatus] = []
        self.commits: list[Commit] = []
        self.runner = TaskRunner(self)
        self.runner.busy_changed.connect(self._on_busy)

        self.setWindowTitle("CADSync")
        self.resize(1200, 760)
        self._build_toolbar()
        self._build_tabs()
        self.statusBar().showMessage("Ready")

        self._timer = QTimer(self)
        self._timer.timeout.connect(self._auto_refresh)
        self._timer.start(AUTO_REFRESH_MS)

        self._reload_project_list()
        QTimer.singleShot(0, self._startup)

    # ------------------------------------------------------------------ layout

    def _build_toolbar(self) -> None:
        tb = QToolBar("Main")
        tb.setMovable(False)
        tb.setToolButtonStyle(Qt.ToolButtonTextOnly)
        self.addToolBar(tb)

        tb.addWidget(QLabel(" Project: "))
        self.project_combo = QComboBox()
        self.project_combo.setMinimumWidth(200)
        self.project_combo.currentIndexChanged.connect(self._on_project_changed)
        tb.addWidget(self.project_combo)
        tb.addSeparator()

        def act(text: str, slot, shortcut: str | None = None, tip: str = "") -> QAction:
            a = QAction(text, self)
            a.triggered.connect(slot)
            if shortcut:
                a.setShortcut(QKeySequence(shortcut))
            a.setToolTip(tip or text)
            tb.addAction(a)
            return a

        self.a_refresh = act("⟳ Refresh", self.refresh, "F5", "Re-check the local and shared folders (F5)")
        self.a_pull = act("⬇ Pull", self.pull, "Ctrl+P", "Download newer versions committed by teammates")
        self.a_lock = act("🔒 Lock", self.lock, "Ctrl+L", "Check out the selected files before you edit them")
        self.a_unlock = act("🔓 Unlock", self.unlock, "Ctrl+U", "Release your locks on the selected files")
        self.a_commit = act("⬆ Commit…", self.commit, "Ctrl+Return", "Upload the checked files with a message")
        tb.addSeparator()
        act("📁 Open folder", self.open_local_folder, tip="Open your local project folder in Explorer")
        act("＋ Add project…", self.add_project)
        act("👤 Name…", self.change_name)
        self.repo_actions = [self.a_refresh, self.a_pull, self.a_lock, self.a_unlock, self.a_commit]

    def _build_tabs(self) -> None:
        self.tabs = QTabWidget()
        self.setCentralWidget(self.tabs)
        self.tabs.addTab(self._build_files_tab(), "Files")
        self.tabs.addTab(self._build_history_tab(), "History")
        self.tabs.currentChanged.connect(lambda i: i == 1 and self.refresh_history())

    def _build_files_tab(self) -> QWidget:
        w = QWidget()
        lay = QVBoxLayout(w)
        top = QHBoxLayout()
        self.summary_label = QLabel("")
        top.addWidget(self.summary_label)
        top.addStretch()
        top.addWidget(QLabel("Show:"))
        self.filter_combo = QComboBox()
        for value, label in FILTERS:
            self.filter_combo.addItem(label, value)
        self.filter_combo.currentIndexChanged.connect(self._fill_files)
        top.addWidget(self.filter_combo)
        check_all = QPushButton("Check all changes")
        check_all.clicked.connect(self._check_all_changes)
        top.addWidget(check_all)
        lay.addLayout(top)

        self.files = QTreeWidget()
        self.files.setHeaderLabels(["File", "Status", "Lock", "Last committed by", "When"])
        self.files.setRootIsDecorated(False)
        self.files.setSortingEnabled(True)
        self.files.sortByColumn(0, Qt.AscendingOrder)
        self.files.setSelectionMode(QAbstractItemView.ExtendedSelection)
        self.files.setContextMenuPolicy(Qt.CustomContextMenu)
        self.files.customContextMenuRequested.connect(self._files_menu)
        self.files.itemDoubleClicked.connect(lambda item, _: self._open_file(item.data(0, Qt.UserRole)))
        hdr = self.files.header()
        hdr.setSectionResizeMode(0, QHeaderView.Stretch)
        for i in range(1, 5):
            hdr.setSectionResizeMode(i, QHeaderView.ResizeToContents)
        lay.addWidget(self.files)

        hint = QLabel(
            "Tick files to commit. Lock/Unlock/Pull act on ticked files, or on the selected rows "
            "if nothing is ticked. Right-click a file for its history."
        )
        hint.setStyleSheet("color: gray;")
        lay.addWidget(hint)
        return w

    def _build_history_tab(self) -> QWidget:
        split = QSplitter(Qt.Horizontal)
        self.commit_list = QTreeWidget()
        self.commit_list.setHeaderLabels(["Message", "Author", "When", "Files"])
        self.commit_list.setRootIsDecorated(False)
        self.commit_list.header().setSectionResizeMode(0, QHeaderView.Stretch)
        self.commit_list.itemSelectionChanged.connect(self._show_commit)
        split.addWidget(self.commit_list)

        right = QWidget()
        rl = QVBoxLayout(right)
        self.commit_detail = QLabel("Select a commit.")
        self.commit_detail.setWordWrap(True)
        self.commit_detail.setTextInteractionFlags(Qt.TextSelectableByMouse)
        self.commit_detail.setAlignment(Qt.AlignTop | Qt.AlignLeft)
        rl.addWidget(self.commit_detail)
        self.commit_files = QTreeWidget()
        self.commit_files.setHeaderLabels(["Change", "File"])
        self.commit_files.setRootIsDecorated(False)
        self.commit_files.header().setSectionResizeMode(1, QHeaderView.Stretch)
        self.commit_files.itemSelectionChanged.connect(self._update_history_buttons)
        rl.addWidget(self.commit_files, 1)
        row = QHBoxLayout()
        self.h_restore = QPushButton("Restore this version")
        self.h_restore.setToolTip("Copy this version of the file into your local folder (then commit it)")
        self.h_export = QPushButton("Save a copy as…")
        self.h_filehist = QPushButton("File history…")
        self.h_restore.clicked.connect(lambda: self._history_file_action("restore"))
        self.h_export.clicked.connect(lambda: self._history_file_action("export"))
        self.h_filehist.clicked.connect(lambda: self._history_file_action("history"))
        for b in (self.h_restore, self.h_export, self.h_filehist):
            row.addWidget(b)
        row.addStretch()
        rl.addLayout(row)
        split.addWidget(right)
        split.setSizes([620, 560])
        self._update_history_buttons()
        return split

    # ----------------------------------------------------------------- projects

    def _startup(self) -> None:
        if not self.cfg.display_name:
            self.change_name(first_run=True)
        if not self.cfg.projects:
            QMessageBox.information(
                self, "CADSync",
                "Let's connect your first project: your local Inventor folder and the team's "
                "shared Google Drive folder.",
            )
            self.add_project()

    def _reload_project_list(self) -> None:
        self.project_combo.blockSignals(True)
        self.project_combo.clear()
        for p in self.cfg.projects:
            self.project_combo.addItem(p.name, p.name)
        idx = self.project_combo.findData(self.cfg.last_project)
        self.project_combo.setCurrentIndex(max(idx, 0) if self.cfg.projects else -1)
        self.project_combo.blockSignals(False)
        self._on_project_changed()

    def _on_project_changed(self) -> None:
        name = self.project_combo.currentData()
        project = self.cfg.find_project(name) if name else None
        self.repo = None
        self.statuses, self.commits = [], []
        self.files.clear()
        self.commit_list.clear()
        if project is None:
            self.summary_label.setText("No project. Click “Add project…”.")
            self._update_actions()
            return
        self.cfg.last_project = project.name
        self.cfg.save()
        try:
            self.repo = open_repository(project, self.cfg)
        except (CADSyncError, RemoteError, OSError) as e:
            self.summary_label.setText(f"⚠ {e}")
        self.setWindowTitle(f"CADSync: {project.name}")
        self._update_actions()
        self.refresh()

    def add_project(self) -> None:
        if not self.cfg.display_name:
            self.change_name(first_run=True)
            if not self.cfg.display_name:
                return
        dlg = ProjectDialog(self)
        if dlg.exec() != ProjectDialog.Accepted:
            return
        project = ProjectConfig(dlg.name.text().strip(), str(Path(dlg.local.text()).resolve()), dlg.remote.text().strip())
        backend = FolderBackend(project.remote_path)

        def finish(_=None) -> None:
            Path(project.local_path).mkdir(parents=True, exist_ok=True)
            self.cfg.add_project(project)
            self.cfg.save()
            self._reload_project_list()

        if backend.is_initialized():
            finish()
            return
        answer = QMessageBox.question(
            self, "Set up shared folder",
            f"{project.remote_path} isn't a CADSync shared folder yet.\n\n"
            "Set it up now? Files already in it are recorded as the first commit "
            "(\"Initial import\"). Only ONE person on the team needs to do this.",
        )
        if answer != QMessageBox.Yes:
            return
        self._run(
            "Setting up shared folder (hashing existing files)…",
            lambda: init_remote(backend, self.cfg.user, project.name, import_existing=True),
            finish,
        )

    def change_name(self, first_run: bool = False) -> None:
        dlg = NameDialog(self, self.cfg.display_name)
        if not first_run:
            dlg.setWindowTitle("Your display name")
        if dlg.exec() == NameDialog.Accepted:
            self.cfg.display_name = dlg.name
            self.cfg.save()
            if self.repo:
                self.repo.user = self.cfg.user

    def open_local_folder(self) -> None:
        if self.repo:
            os.startfile(self.repo.root)  # type: ignore[attr-defined]

    # ------------------------------------------------------------------ helpers

    def _run(self, message: str, fn, on_done) -> None:
        self.statusBar().showMessage(message)
        self.runner.run(fn, on_done, self._on_error)

    def _on_error(self, e: Exception) -> None:
        self.statusBar().showMessage("Error")
        if isinstance(e, CommitError):
            QMessageBox.warning(self, "Can't commit", "\n\n".join(e.problems))
        elif isinstance(e, (CADSyncError, RemoteError)):
            QMessageBox.warning(self, "CADSync", str(e))
        else:
            QMessageBox.critical(self, "Unexpected error", f"{type(e).__name__}: {e}")
        self.refresh()

    def _on_busy(self, busy: bool) -> None:
        self._update_actions()
        if busy:
            self.setCursor(Qt.BusyCursor)
        else:
            self.unsetCursor()

    def _update_actions(self) -> None:
        enabled = self.repo is not None and not self.runner.busy
        for a in self.repo_actions:
            a.setEnabled(enabled)

    def _auto_refresh(self) -> None:
        if self.repo and not self.runner.busy and self.isActiveWindow():
            self.refresh(quiet=True)

    def _targets(self) -> list[str]:
        """Ticked files, or else the selected rows."""
        checked = []
        it = QTreeWidgetItemIterator(self.files)
        while it.value():
            item = it.value()
            if item.checkState(0) == Qt.Checked:
                checked.append(item.data(0, Qt.UserRole))
            it += 1
        if checked:
            return checked
        return [i.data(0, Qt.UserRole) for i in self.files.selectedItems()]

    def _checked_paths(self) -> set[str]:
        out = set()
        it = QTreeWidgetItemIterator(self.files)
        while it.value():
            if it.value().checkState(0) == Qt.Checked:
                out.add(it.value().data(0, Qt.UserRole))
            it += 1
        return out

    def _open_file(self, rel: str) -> None:
        if self.repo:
            p = self.repo.abspath(rel)
            if p.exists():
                os.startfile(p)  # type: ignore[attr-defined]

    def _show_in_explorer(self, rel: str) -> None:
        if self.repo:
            p = self.repo.abspath(rel)
            if p.exists():
                subprocess.run(["explorer", "/select,", str(p)])
            else:
                os.startfile(p.parent if p.parent.exists() else self.repo.root)  # type: ignore[attr-defined]

    # ------------------------------------------------------------------ status

    def refresh(self, quiet: bool = False) -> None:
        if not self.repo or self.runner.busy:
            return
        repo = self.repo

        def work():
            snap = repo.snapshot()
            return repo.status(snapshot=snap), list(reversed(snap.commits))

        def done(result) -> None:
            self.statuses, self.commits = result
            self._fill_files()
            if self.tabs.currentIndex() == 1:
                self.refresh_history(use_cached=True)
            self.statusBar().showMessage(f"Refreshed {format_local_time(now_iso())}")

        self.statusBar().showMessage("Checking files…" if not quiet else self.statusBar().currentMessage())
        self.runner.run(work, done, (lambda e: self.summary_label.setText(f"⚠ {e}")) if quiet else self._on_error)

    def _fill_files(self) -> None:
        keep_checked = self._checked_paths()
        mode = self.filter_combo.currentData()
        self.files.setSortingEnabled(False)
        self.files.clear()
        counts: dict[FileState, int] = {}
        locked_others = 0
        for s in self.statuses:
            counts[s.state] = counts.get(s.state, 0) + 1
            locked_others += s.locked_by_other
            if mode == "changes" and s.state == FileState.UP_TO_DATE and not s.lock:
                continue
            if mode == "mine" and not s.has_local_changes:
                continue
            self._add_file_item(s, s.path in keep_checked)
        self.files.setSortingEnabled(True)

        parts = []
        if counts.get(FileState.MODIFIED) or counts.get(FileState.NEW) or counts.get(FileState.DELETED):
            n = sum(counts.get(x, 0) for x in (FileState.MODIFIED, FileState.NEW, FileState.DELETED))
            parts.append(f"{n} local change(s)")
        if counts.get(FileState.OUT_OF_DATE):
            parts.append(f"<span style='color:{STATE_COLORS[FileState.OUT_OF_DATE]}'><b>"
                         f"{counts[FileState.OUT_OF_DATE]} out of date, so pull!</b></span>")
        if counts.get(FileState.CONFLICT):
            parts.append(f"<span style='color:#c62828'><b>{counts[FileState.CONFLICT]} conflict(s)</b></span>")
        if locked_others:
            parts.append(f"{locked_others} locked by others")
        total = len(self.statuses)
        self.summary_label.setText(
            " · ".join(parts) if parts else f"✓ Everything is up to date ({total} files)."
        )

    def _add_file_item(self, s: FileStatus, checked: bool) -> None:
        lc = s.last_commit
        status_text = s.describe()
        if s.unlocked_edit:
            status_text += "  ⚠ not locked"
        item = QTreeWidgetItem(
            self.files,
            [s.path, status_text, s.lock_text(), lc.author_name if lc else "",
             format_local_time(lc.timestamp) if lc else ""],
        )
        item.setData(0, Qt.UserRole, s.path)
        if s.has_local_changes:
            item.setFlags(item.flags() | Qt.ItemIsUserCheckable)
            item.setCheckState(0, Qt.Checked if checked else Qt.Unchecked)
        color = STATE_COLORS.get(s.state)
        if color:
            item.setForeground(1, QBrush(QColor(color)))
        if s.state == FileState.CONFLICT:
            f = QFont()
            f.setBold(True)
            item.setFont(1, f)
        if s.lock:
            item.setForeground(2, QBrush(QColor(LOCKED_OTHER_COLOR if s.locked_by_other else "#1a7f37")))
            tip = f"{s.lock.user_name} on {s.lock.machine or '?'} since {format_local_time(s.lock.locked_at)}"
            if s.lock.note:
                tip += f"\n“{s.lock.note}”"
            item.setToolTip(2, tip)
        if lc:
            item.setToolTip(3, lc.message)

    def _check_all_changes(self) -> None:
        it = QTreeWidgetItemIterator(self.files)
        while it.value():
            item = it.value()
            if item.flags() & Qt.ItemIsUserCheckable:
                item.setCheckState(0, Qt.Checked)
            it += 1

    def _files_menu(self, pos) -> None:
        item = self.files.itemAt(pos)
        if not item:
            return
        rel = item.data(0, Qt.UserRole)
        if not item.isSelected():
            self.files.clearSelection()
            item.setSelected(True)
        m = QMenu(self)
        m.addAction("Open", lambda: self._open_file(rel))
        m.addAction("Show in Explorer", lambda: self._show_in_explorer(rel))
        m.addSeparator()
        m.addAction("Lock", self.lock)
        m.addAction("Unlock", self.unlock)
        m.addAction("Force unlock (break someone's lock)…", self.force_unlock)
        m.addAction("Pull this file", lambda: self.pull([rel]))
        m.addSeparator()
        m.addAction("History…", lambda: self.show_file_history(rel))
        m.exec(self.files.viewport().mapToGlobal(pos))

    # ------------------------------------------------------------------ actions

    def pull(self, paths: list[str] | None = None) -> None:
        if not self.repo:
            return
        paths = paths if paths else None
        wanted = None if paths is None else {p.casefold() for p in paths}
        conflicts = [
            s for s in self.statuses
            if s.state == FileState.CONFLICT and (wanted is None or s.path.casefold() in wanted)
        ]
        resolutions: dict[str, str] = {}
        if conflicts:
            dlg = ConflictDialog(self, conflicts)
            if dlg.exec() != ConflictDialog.Accepted:
                return
            resolutions = dlg.resolutions()
        repo = self.repo

        def done(res) -> None:
            show_result(self, "Pull", res, f"Pulled {len(res.done)} file(s).")
            self.refresh()

        self._run("Pulling…", lambda: repo.pull(paths, resolutions), done)

    def lock(self) -> None:
        targets = self._targets()
        if not self.repo or not targets:
            QMessageBox.information(self, "Lock", "Select or tick the files to lock first.")
            return
        note, ok = QInputDialog.getText(self, "Lock files", f"Locking {len(targets)} file(s). Note (optional):")
        if not ok:
            return
        repo = self.repo

        def done(res) -> None:
            if not res.ok or res.warnings:
                show_result(self, "Lock", res, f"Locked {len(res.done)} file(s).")
            else:
                self.statusBar().showMessage(f"Locked {len(res.done)} file(s).")
            self.refresh()

        self._run("Locking…", lambda: repo.lock(targets, note=note.strip()), done)

    def unlock(self, force: bool = False) -> None:
        targets = self._targets()
        if not self.repo or not targets:
            QMessageBox.information(self, "Unlock", "Select or tick the files to unlock first.")
            return
        repo = self.repo

        def done(res) -> None:
            if not res.ok or res.warnings:
                show_result(self, "Unlock", res, f"Unlocked {len(res.done)} file(s).")
            else:
                self.statusBar().showMessage(f"Unlocked {len(res.done)} file(s).")
            self.refresh()

        self._run("Unlocking…", lambda: repo.unlock(targets, force=force), done)

    def force_unlock(self) -> None:
        if QMessageBox.warning(
            self, "Force unlock",
            "This breaks another person's lock. Only do it if they're not working on the file "
            "(e.g. they forgot to unlock it and went home). Any unsaved work of theirs may conflict.",
            QMessageBox.Ok | QMessageBox.Cancel,
        ) == QMessageBox.Ok:
            self.unlock(force=True)

    def commit(self) -> None:
        if not self.repo:
            return
        targets = sorted(self._checked_paths())
        if not targets:
            targets = [p for p in self._targets()]
        if not targets:
            QMessageBox.information(self, "Commit", "Tick the changed files you want to commit.")
            return
        repo = self.repo

        def got_preflight(pre) -> None:
            if pre.blocking:
                QMessageBox.warning(self, "Can't commit", "\n\n".join(pre.blocking))
                return
            dlg = CommitDialog(self, pre.selected, [str(w) for w in pre.warnings])
            if dlg.exec() != CommitDialog.Accepted:
                self.statusBar().showMessage("Commit cancelled")
                return
            paths = [s.path for s in pre.selected]
            message, keep = dlg.text, dlg.keep_locks.isChecked()

            def committed(result) -> None:
                QMessageBox.information(
                    self, "Committed",
                    f"Committed {len(result.commit.files)} file(s) as {result.commit.id}.\n\n"
                    "Teammates will see it once Google Drive syncs (usually under a minute).",
                )
                self.refresh()

            self._run("Committing and uploading…", lambda: repo.commit(paths, message, keep_locks=keep), committed)

        self._run("Checking files…", lambda: repo.preflight_commit(targets), got_preflight)

    # ------------------------------------------------------------------ history

    def refresh_history(self, use_cached: bool = False) -> None:
        if not self.repo:
            return
        if use_cached and self.commits:
            self._fill_history()
            return
        repo = self.repo

        def done(commits) -> None:
            self.commits = commits
            self._fill_history()

        if not self.runner.busy:
            self._run("Loading history…", repo.history, done)

    def _fill_history(self) -> None:
        selected = self._selected_commit()
        self.commit_list.clear()
        for c in self.commits:
            item = QTreeWidgetItem(
                self.commit_list, [c.summary, c.author_name, format_local_time(c.timestamp), str(len(c.files))]
            )
            item.setData(0, Qt.UserRole, c.id)
            item.setToolTip(0, c.message)
            if selected and c.id == selected.id:
                item.setSelected(True)
        self.statusBar().showMessage(f"{len(self.commits)} commits")

    def _selected_commit(self) -> Commit | None:
        items = self.commit_list.selectedItems() if hasattr(self, "commit_list") else []
        if not items:
            return None
        cid = items[0].data(0, Qt.UserRole)
        return next((c for c in self.commits if c.id == cid), None)

    def _show_commit(self) -> None:
        c = self._selected_commit()
        self.commit_files.clear()
        if not c:
            self.commit_detail.setText("Select a commit.")
            self._update_history_buttons()
            return
        msg = c.message.strip().replace("&", "&amp;").replace("<", "&lt;").replace("\n", "<br>")
        self.commit_detail.setText(
            f"<b>{msg}</b><br><br>{c.author_name} on {c.machine or '?'} · "
            f"{format_local_time(c.timestamp)} · commit <code>{c.id}</code>"
        )
        icons = {Action.ADDED: "＋ added", Action.MODIFIED: "✎ modified", Action.DELETED: "✕ deleted"}
        for f in c.files:
            item = QTreeWidgetItem(self.commit_files, [icons[f.action], f.path])
            item.setData(0, Qt.UserRole, (f.path, f.action == Action.DELETED))
        self._update_history_buttons()

    def _update_history_buttons(self) -> None:
        has = bool(self.commit_files.selectedItems())
        for b in (self.h_restore, self.h_export, self.h_filehist):
            b.setEnabled(has)

    def _history_file_action(self, kind: str) -> None:
        c = self._selected_commit()
        items = self.commit_files.selectedItems()
        if not c or not items:
            return
        path, deleted = items[0].data(0, Qt.UserRole)
        if kind == "history":
            self.show_file_history(path)
        elif kind == "restore":
            self.restore_version(path, c.id, deleted)
        else:
            self.export_version(path, c.id, deleted)

    def show_file_history(self, rel: str) -> None:
        if not self.repo:
            return
        repo = self.repo

        def done(entries) -> None:
            FileHistoryDialog(self, rel, entries, self.restore_version, self.export_version).exec()

        self._run("Loading file history…", lambda: repo.file_history(rel), done)

    def restore_version(self, rel: str, commit_id: str, before: bool) -> None:
        if not self.repo:
            return
        which = "the version from just before it was deleted" if before else f"the version from commit {commit_id}"
        if QMessageBox.question(
            self, "Restore",
            f"Replace your local {rel} with {which}?\n\n"
            "Your current local file is backed up to .cadsync\\backups. To make the restored "
            "version the latest for everyone, lock and commit it afterwards.",
        ) != QMessageBox.Yes:
            return
        repo = self.repo

        def done(res) -> None:
            show_result(self, "Restore", res, f"Restored {rel}.")
            self.tabs.setCurrentIndex(0)
            self.refresh()

        self._run("Restoring…", lambda: repo.restore(rel, commit_id, before=before), done)

    def export_version(self, rel: str, commit_id: str, before: bool) -> None:
        if not self.repo:
            return
        stem, suffix = Path(rel).stem, Path(rel).suffix
        default = str(Path.home() / "Desktop" / f"{stem}@{commit_id[:7]}{suffix}")
        dest, _ = QFileDialog.getSaveFileName(self, "Save a copy of this version", default)
        if not dest:
            return
        repo = self.repo
        self._run(
            "Saving copy…",
            lambda: repo.export_version(rel, commit_id, dest, before=before),
            lambda p: self.statusBar().showMessage(f"Saved {p}"),
        )
