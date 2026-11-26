"""python -m avito_scraper [run|serve|scan] [--config config.toml]"""

from __future__ import annotations

import argparse
import logging
import sys
import threading
import webbrowser
from pathlib import Path

from . import config as cfg
from .monitor import Monitor
from .storage import Store
from .web import serve
from .window import open_window


def main() -> None:
    # Консоль Windows по умолчанию в cp1251 и падает на «₽».
    for stream in (sys.stdout, sys.stderr):
        if hasattr(stream, "reconfigure"):
            stream.reconfigure(encoding="utf-8", errors="replace")

    parser = argparse.ArgumentParser(prog="avito_scraper", description="Мониторинг Авито с картой объявлений")
    parser.add_argument("command", nargs="?", default="run", choices=["run", "serve", "scan"],
                        help="run — мониторинг и карта; serve — только карта; scan — один проход и выход")
    parser.add_argument("--config", default="config.toml")
    parser.add_argument("--no-browser", action="store_true", help="не открывать карту")
    parser.add_argument("--tab", action="store_true", help="открыть карту вкладкой браузера, а не окном")
    parser.add_argument("-v", "--verbose", action="store_true")
    args = parser.parse_args()

    logging.basicConfig(level=logging.DEBUG if args.verbose else logging.INFO,
                        format="%(asctime)s %(levelname)-7s %(message)s", datefmt="%H:%M:%S")
    logging.getLogger("curl_cffi").setLevel(logging.WARNING)

    conf = cfg.load(args.config)
    store = Store(conf.settings.db)
    monitor = Monitor(conf.settings, store)
    for spec in conf.searches:
        monitor.refilter(store.upsert_search(spec), spec)

    if args.command == "scan":
        monitor.scan_all()
        return

    if args.command == "run":
        threading.Thread(target=monitor.run_forever, daemon=True, name="monitor").start()

    server = serve(store, monitor, conf.settings.host, conf.settings.port)
    if not args.no_browser:
        url = f"http://{conf.settings.host}:{server.server_address[1]}"
        if args.tab:
            webbrowser.open(url)
        else:
            open_window(url, str(Path(conf.settings.db).resolve().parent / ".window"))
    try:
        server.serve_forever()
    except KeyboardInterrupt:
        pass
    finally:
        monitor.stop()
        server.server_close()


if __name__ == "__main__":
    main()
