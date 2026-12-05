"""Entry point for the desktop app: `cadsync-gui` or `python -m cadsync gui`."""

from __future__ import annotations

import logging
import sys


def main() -> int:
    try:
        from PySide6.QtWidgets import QApplication
    except ImportError:
        print(
            "The CADSync desktop app needs PySide6. Install it with:\n"
            "    pip install \"cadsync[gui]\"   (or: pip install PySide6)",
            file=sys.stderr,
        )
        return 1

    from ..config import load_config
    from .main_window import MainWindow

    logging.basicConfig(level=logging.INFO, format="%(levelname)s %(name)s: %(message)s")
    app = QApplication.instance() or QApplication(sys.argv)
    app.setApplicationName("CADSync")
    app.setStyle("Fusion")
    win = MainWindow(load_config())
    win.show()
    return app.exec()


if __name__ == "__main__":
    raise SystemExit(main())
