"""Dialogs: name, project, commit, conflicts, file history, results."""

from __future__ import annotations

from collections.abc import Callable, Sequence
from pathlib import Path

from PySide6.QtCore import Qt
from PySide6.QtWidgets import (
    QAbstractItemView,
    QCheckBox,
    QComboBox,
    QDialog,
    QDialogButtonBox,
    QFileDialog,
    QFormLayout,
    QHBoxLayout,
    QHeaderView,
    QLabel,
    QLineEdit,
    QMessageBox,
    QPlainTextEdit,
    QPushButton,
    QTreeWidget,
    QTreeWidgetItem,
    QVBoxLayout,
    QWidget,
)

from ..fsutil import format_local_time
from ..models import Action, Commit, CommitFile, FileStatus, OperationResult


def show_result(parent: QWidget, title: str, res: OperationResult, success_text: str) -> None:
    """Summarise an OperationResult in a message box."""
    lines = res.summary_lines()
    if res.errors:
        icon, text = QMessageBox.Warning, f"{len(res.errors)} file(s) failed."
    elif res.skipped or res.warnings:
        icon, text = QMessageBox.Information, success_text if res.done else "Nothing was changed."
    else:
        icon, text = QMessageBox.Information, success_text if res.done else "Nothing to do."
    box = QMessageBox(icon, title, text, QMessageBox.Ok, parent)
    if res.warnings or res.errors or res.skipped:
        box.setInformativeText("\n".join(lines[:12]) + ("\n…" if len(lines) > 12 else ""))
    if lines:
        box.setDetailedText("\n".join(lines))
    box.exec()


class NameDialog(QDialog):
    def __init__(self, parent: QWidget | None = None, current: str = ""):
        super().__init__(parent)
        self.setWindowTitle("Welcome to CADSync")
        lay = QVBoxLayout(self)
        lay.addWidget(QLabel("What's your name? Teammates will see it on your commits and locks."))
        self.edit = QLineEdit(current)
        self.edit.setPlaceholderText("e.g. Alex Chen")
        lay.addWidget(self.edit)
        self.buttons = QDialogButtonBox(QDialogButtonBox.Ok | QDialogButtonBox.Cancel)
        self.buttons.accepted.connect(self.accept)
        self.buttons.rejected.connect(self.reject)
        lay.addWidget(self.buttons)
        self.edit.textChanged.connect(self._update)
        self._update()

    def _update(self) -> None:
        self.buttons.button(QDialogButtonBox.Ok).setEnabled(bool(self.name))

    @property
    def name(self) -> str:
        return self.edit.text().strip()


class ProjectDialog(QDialog):
    def __init__(self, parent: QWidget | None = None):
        super().__init__(parent)
        self.setWindowTitle("Add project")
        self.setMinimumWidth(560)
        form = QFormLayout(self)
        self.name = QLineEdit()
        self.name.setPlaceholderText("e.g. Robot 2027")
        self.local = QLineEdit()
        self.remote = QLineEdit()
        form.addRow("Project name", self.name)
        form.addRow("Your local folder", self._with_browse(self.local, "Choose your local Inventor project folder"))
        form.addRow("Shared Drive folder", self._with_browse(self.remote, "Choose the shared Google Drive folder"))
        hint = QLabel(
            "The shared folder is the team's folder inside Google Drive for Desktop, "
            "e.g. G:\\Shared drives\\Robotics\\TeamCAD. Your local folder can be empty "
            "(you'll download everything) or your existing copy."
        )
        hint.setWordWrap(True)
        form.addRow(hint)
        self.buttons = QDialogButtonBox(QDialogButtonBox.Ok | QDialogButtonBox.Cancel)
        self.buttons.accepted.connect(self._accept)
        self.buttons.rejected.connect(self.reject)
        form.addRow(self.buttons)

    def _with_browse(self, edit: QLineEdit, caption: str) -> QWidget:
        w = QWidget()
        h = QHBoxLayout(w)
        h.setContentsMargins(0, 0, 0, 0)
        h.addWidget(edit)
        b = QPushButton("Browse…")
        b.clicked.connect(lambda: self._browse(edit, caption))
        h.addWidget(b)
        return w

    def _browse(self, edit: QLineEdit, caption: str) -> None:
        d = QFileDialog.getExistingDirectory(self, caption, edit.text())
        if d:
            edit.setText(str(Path(d)))
            if edit is self.remote and not self.name.text():
                self.name.setText(Path(d).name)

    def _accept(self) -> None:
        if not (self.name.text().strip() and self.local.text().strip() and self.remote.text().strip()):
            QMessageBox.warning(self, "Add project", "Fill in all three fields.")
            return
        if not Path(self.remote.text()).is_dir():
            QMessageBox.warning(
                self, "Add project",
                "The shared folder doesn't exist. Is Google Drive for Desktop running?",
            )
            return
        if Path(self.local.text()).resolve() == Path(self.remote.text()).resolve():
            QMessageBox.warning(self, "Add project", "Your local folder must be different from the shared folder.")
            return
        self.accept()


class CommitDialog(QDialog):
    """Shows what will be committed and any warnings, and asks for a message."""

    def __init__(self, parent: QWidget, selected: Sequence[FileStatus], warnings: Sequence[str]):
        super().__init__(parent)
        self.setWindowTitle(f"Commit {len(selected)} file(s)")
        self.resize(640, 480)
        lay = QVBoxLayout(self)

        files = QTreeWidget()
        files.setHeaderLabels(["File", "Change"])
        files.setRootIsDecorated(False)
        for s in selected:
            QTreeWidgetItem(files, [s.path, s.describe()])
        files.header().setSectionResizeMode(0, QHeaderView.Stretch)
        lay.addWidget(files, 2)

        if warnings:
            warn = QLabel("⚠ " + "\n⚠ ".join(warnings))
            warn.setWordWrap(True)
            warn.setStyleSheet(
                "background:#fff4ce; color:#5c4400; border:1px solid #e0c060; padding:8px; border-radius:4px;"
            )
            lay.addWidget(warn)

        lay.addWidget(QLabel("Commit message (what did you change, and why?):"))
        self.message = QPlainTextEdit()
        self.message.setPlaceholderText("e.g. Widen intake bracket to fit the new 2\" roller")
        lay.addWidget(self.message, 1)
        self.keep_locks = QCheckBox("Keep these files locked (I'm still working on them)")
        lay.addWidget(self.keep_locks)

        self.buttons = QDialogButtonBox(QDialogButtonBox.Cancel)
        self.commit_btn = self.buttons.addButton(
            "Commit anyway" if warnings else "Commit & push", QDialogButtonBox.AcceptRole
        )
        self.buttons.accepted.connect(self.accept)
        self.buttons.rejected.connect(self.reject)
        lay.addWidget(self.buttons)
        self.message.textChanged.connect(self._update)
        self._update()
        self.message.setFocus()

    def _update(self) -> None:
        self.commit_btn.setEnabled(bool(self.text))

    @property
    def text(self) -> str:
        return self.message.toPlainText().strip()


class ConflictDialog(QDialog):
    """Lets the user decide, per conflicting file, which version to keep."""

    CHOICES = [
        ("skip", "Decide later (skip)"),
        ("theirs", "Take theirs (my copy is backed up)"),
        ("mine", "Keep mine (I'll commit it)"),
    ]

    def __init__(self, parent: QWidget, conflicts: Sequence[FileStatus]):
        super().__init__(parent)
        self.setWindowTitle("Conflicts")
        self.resize(760, 360)
        lay = QVBoxLayout(self)
        lay.addWidget(QLabel(
            "These files were changed by you AND committed by someone else. Inventor files "
            "can't be merged, so choose which version to keep. \"Take theirs\" saves your "
            "copy in .cadsync\\backups first."
        ))
        self.tree = QTreeWidget()
        self.tree.setHeaderLabels(["File", "Changed by", "Choice"])
        self.tree.setRootIsDecorated(False)
        self._combos: dict[str, QComboBox] = {}
        for s in conflicts:
            who = s.last_commit.author_name if s.last_commit else "?"
            when = format_local_time(s.last_commit.timestamp) if s.last_commit else ""
            item = QTreeWidgetItem(self.tree, [s.path, f"{who} ({when})", ""])
            combo = QComboBox()
            for value, label in self.CHOICES:
                combo.addItem(label, value)
            self.tree.setItemWidget(item, 2, combo)
            self._combos[s.path] = combo
        self.tree.header().setSectionResizeMode(0, QHeaderView.Stretch)
        lay.addWidget(self.tree)
        buttons = QDialogButtonBox(QDialogButtonBox.Ok | QDialogButtonBox.Cancel)
        buttons.button(QDialogButtonBox.Ok).setText("Pull")
        buttons.accepted.connect(self.accept)
        buttons.rejected.connect(self.reject)
        lay.addWidget(buttons)

    def resolutions(self) -> dict[str, str]:
        return {p: c.currentData() for p, c in self._combos.items()}


class FileHistoryDialog(QDialog):
    """Every version of one file, with restore / save-a-copy buttons."""

    def __init__(
        self,
        parent: QWidget,
        path: str,
        entries: Sequence[tuple[Commit, CommitFile]],
        on_restore: Callable[[str, str, bool], None],
        on_export: Callable[[str, str, bool], None],
    ):
        super().__init__(parent)
        self.setWindowTitle(f"History of {path}")
        self.resize(820, 420)
        self.path = path
        lay = QVBoxLayout(self)
        self.tree = QTreeWidget()
        self.tree.setHeaderLabels(["When", "Who", "Change", "Message", "Commit"])
        self.tree.setRootIsDecorated(False)
        self.tree.setSelectionMode(QAbstractItemView.SingleSelection)
        for c, f in entries:
            item = QTreeWidgetItem(
                self.tree,
                [format_local_time(c.timestamp), c.author_name, f.action.value, c.summary, c.id],
            )
            item.setData(0, Qt.UserRole, (c.id, f.action == Action.DELETED))
        self.tree.header().setSectionResizeMode(3, QHeaderView.Stretch)
        lay.addWidget(self.tree)
        if not entries:
            lay.addWidget(QLabel("This file has never been committed."))

        row = QHBoxLayout()
        self.restore_btn = QPushButton("Restore this version")
        self.restore_btn.setToolTip("Copies this version into your local folder. Then lock and commit it.")
        self.export_btn = QPushButton("Save a copy as…")
        close = QPushButton("Close")
        row.addWidget(self.restore_btn)
        row.addWidget(self.export_btn)
        row.addStretch()
        row.addWidget(close)
        lay.addLayout(row)
        close.clicked.connect(self.reject)
        self.restore_btn.clicked.connect(lambda: self._fire(on_restore))
        self.export_btn.clicked.connect(lambda: self._fire(on_export))
        self.tree.itemSelectionChanged.connect(self._update)
        self._update()

    def _update(self) -> None:
        has = bool(self.tree.selectedItems())
        self.restore_btn.setEnabled(has)
        self.export_btn.setEnabled(has)

    def _fire(self, cb: Callable[[str, str, bool], None]) -> None:
        items = self.tree.selectedItems()
        if items:
            commit_id, deleted = items[0].data(0, Qt.UserRole)
            # For a "deleted" entry, use the version from just before it was deleted.
            cb(self.path, commit_id, deleted)
