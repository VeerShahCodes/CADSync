"""Run slow work (copying to/from Google Drive, hashing) off the UI thread."""

from __future__ import annotations

import logging
import traceback
from collections.abc import Callable
from typing import Any

from PySide6.QtCore import QObject, QRunnable, QThreadPool, Signal, Slot

log = logging.getLogger(__name__)


class _Job(QRunnable):
    def __init__(self, runner: TaskRunner, fn: Callable[[], Any], on_done, on_error):
        super().__init__()
        self.runner, self.fn, self.on_done, self.on_error = runner, fn, on_done, on_error

    def run(self) -> None:
        try:
            value, cb = self.fn(), self.on_done
        except Exception as e:  # reported to the UI
            log.error("Background task failed:\n%s", traceback.format_exc())
            value, cb = e, self.on_error
        # Emitting a signal owned by a main-thread object queues the call onto the UI thread.
        self.runner._finished.emit(cb, value)


class TaskRunner(QObject):
    """Runs one background job at a time and calls back on the UI thread."""

    _finished = Signal(object, object)
    busy_changed = Signal(bool)

    def __init__(self, parent: QObject | None = None):
        super().__init__(parent)
        self._pool = QThreadPool(self)
        self._pool.setMaxThreadCount(1)  # Repository isn't thread-safe; one job at a time.
        self._running = 0
        self._finished.connect(self._dispatch)

    @property
    def busy(self) -> bool:
        return self._running > 0

    def run(self, fn: Callable[[], Any], on_done: Callable[[Any], None], on_error: Callable[[Exception], None]) -> None:
        self._running += 1
        if self._running == 1:
            self.busy_changed.emit(True)
        self._pool.start(_Job(self, fn, on_done, on_error))

    @Slot(object, object)
    def _dispatch(self, cb: Callable[[Any], None], value: Any) -> None:
        self._running -= 1
        try:
            cb(value)
        finally:
            if self._running == 0:
                self.busy_changed.emit(False)
