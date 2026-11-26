"""Открыть карту отдельным окном, а не вкладкой.

Edge и Chrome умеют показывать страницу окном приложения (``--app``): без
адресной строки и вкладок, со своим значком на панели задач. Edge есть в
любой Windows 10/11, так что новых зависимостей не нужно. Если ни одного
не нашлось — обычный браузер.
"""

from __future__ import annotations

import os
import shutil
import subprocess
import webbrowser
from pathlib import Path

CANDIDATES = [
    r"%ProgramFiles(x86)%\Microsoft\Edge\Application\msedge.exe",
    r"%ProgramFiles%\Microsoft\Edge\Application\msedge.exe",
    r"%ProgramFiles%\Google\Chrome\Application\chrome.exe",
    r"%LocalAppData%\Google\Chrome\Application\chrome.exe",
]


def find_browser() -> str | None:
    for raw in CANDIDATES:
        path = Path(os.path.expandvars(raw))
        if path.is_file():
            return str(path)
    for name in ("msedge", "google-chrome", "chromium", "chrome"):
        if found := shutil.which(name):
            return found
    return None


def open_window(url: str, profile_dir: str) -> None:
    browser = find_browser()
    if browser is None:
        webbrowser.open(url)
        return
    # Свой профиль: окно не смешивается с основным браузером и помнит свой
    # размер и выбранную тему.
    subprocess.Popen([browser, f"--app={url}", f"--user-data-dir={profile_dir}",
                      "--window-size=1500,900", "--no-first-run", "--no-default-browser-check"])
