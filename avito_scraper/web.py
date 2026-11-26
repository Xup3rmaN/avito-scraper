"""Локальный веб-интерфейс: карта объявлений и JSON для неё."""

from __future__ import annotations

import json
import logging
import re
import time
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
from pathlib import Path
from urllib.parse import parse_qs, urlparse

from .client import build_url
from .config import SearchSpec
from .monitor import Monitor
from .storage import Store

log = logging.getLogger(__name__)
STATIC = Path(__file__).parent / "static"
TYPES = {".html": "text/html; charset=utf-8", ".js": "text/javascript; charset=utf-8",
         ".css": "text/css; charset=utf-8", ".svg": "image/svg+xml"}


def make_handler(store: Store, monitor: Monitor):
    class Handler(BaseHTTPRequestHandler):
        def log_message(self, fmt, *args):
            log.debug(fmt, *args)

        def _json(self, payload, status: int = 200) -> None:
            body = json.dumps(payload, ensure_ascii=False).encode()
            self.send_response(status)
            self.send_header("Content-Type", "application/json; charset=utf-8")
            self.send_header("Content-Length", str(len(body)))
            self.send_header("Cache-Control", "no-store")
            self.end_headers()
            self.wfile.write(body)

        def _static(self, name: str) -> None:
            path = (STATIC / name).resolve()
            if STATIC.resolve() not in path.parents or not path.is_file():
                self.send_error(404)
                return
            body = path.read_bytes()
            self.send_response(200)
            self.send_header("Content-Type", TYPES.get(path.suffix, "application/octet-stream"))
            self.send_header("Content-Length", str(len(body)))
            self.end_headers()
            self.wfile.write(body)

        def do_GET(self):
            url = urlparse(self.path)
            query = parse_qs(url.query)

            if url.path == "/":
                return self._static("index.html")
            if url.path.startswith("/static/"):
                return self._static(url.path.removeprefix("/static/"))

            if url.path == "/api/searches":
                out = []
                for search_id, spec in store.searches():
                    last = store.last_scan(search_id)
                    out.append({"id": search_id, "spec": spec.to_dict(),
                                "lastScan": dict(last) if last else None,
                                "summary": store.summary(search_id),
                                "link": build_url(spec)})
                return self._json(out)

            if url.path == "/api/ads":
                search_id = int(query.get("search", ["0"])[0])
                spec = store.search(search_id)
                if spec is None:
                    return self._json({"error": "нет такого поиска"}, 404)
                return self._json({"now": int(time.time() * 1000), "spec": spec.to_dict(),
                                   "ads": store.map_rows(search_id)})

            if url.path == "/api/status":
                s = monitor.status
                return self._json({"scanning": s.scanning, "error": s.last_error,
                                   "nextRoundAt": s.next_round_at})

            self.send_error(404)

        def do_POST(self):
            url = urlparse(self.path)
            length = int(self.headers.get("Content-Length") or 0)
            try:
                body = json.loads(self.rfile.read(length) or b"{}")
            except json.JSONDecodeError:
                return self._json({"error": "плохой JSON"}, 400)

            if url.path == "/api/searches":
                query = (body.get("query") or "").strip()
                link = query if query.startswith("http") else ""
                name = (body.get("name") or "").strip() or _name_for(query)
                raw = {
                    "name": name,
                    "query": "" if link else query,
                    "url": link,
                    "region": (body.get("region") or "rossiya").strip(),
                    "min_price": _int(body.get("min_price")),
                    "max_price": _int(body.get("max_price")),
                    "include": _list(body.get("include")),
                    "exclude": _list(body.get("exclude")),
                    "pages": max(1, min(10, _int(body.get("pages")) or 2)),
                }
                try:
                    spec = SearchSpec.from_dict(raw)
                except ValueError as e:
                    return self._json({"error": str(e)}, 400)
                search_id = store.upsert_search(spec)
                monitor.scan_in_background(search_id)
                return self._json({"id": search_id})

            if url.path == "/api/scan-all":
                monitor.scan_all_in_background()
                return self._json({"ok": True})

            if m := re.fullmatch(r"/api/searches/(\d+)/scan", url.path):
                monitor.scan_in_background(int(m.group(1)))
                return self._json({"ok": True})

            if m := re.fullmatch(r"/api/searches/(\d+)/delete", url.path):
                store.delete_search(int(m.group(1)))
                return self._json({"ok": True})

            self.send_error(404)

    return Handler


def _int(value) -> int | None:
    try:
        return int(str(value).replace(" ", "")) if value not in (None, "") else None
    except ValueError:
        return None


def _list(value) -> list[str]:
    if isinstance(value, list):
        return [str(v).strip() for v in value if str(v).strip()]
    return [p.strip() for p in str(value or "").split(",") if p.strip()]


def _name_for(query: str) -> str:
    if query.startswith("http"):
        return urlparse(query).path.strip("/").replace("/", " · ")[:60] or "ссылка"
    return query[:60]


def serve(store: Store, monitor: Monitor, host: str, port: int) -> ThreadingHTTPServer:
    """Сервер на первом свободном порту начиная с ``port``."""
    handler = make_handler(store, monitor)
    for candidate in range(port, port + 20):
        try:
            server = ThreadingHTTPServer((host, candidate), handler)
        except OSError:
            log.debug("порт %d занят", candidate)
            continue
        if candidate != port:
            log.warning("порт %d занят, взял %d", port, candidate)
        log.info("карта: http://%s:%d", host, candidate)
        return server
    raise OSError(f"Порты {port}–{port + 19} заняты; укажите другой port в config.toml")
