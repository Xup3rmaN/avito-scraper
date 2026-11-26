"""SQLite: объявления, история цен, попадания в поиски, проходы.

Схема версионируется через ``PRAGMA user_version`` и нумерованные миграции.
Базу не стоит класть в синхронизируемую облаком папку — облачные клиенты
повреждают SQLite.
"""

from __future__ import annotations

import bisect
import json
import sqlite3
import statistics
import threading
import time
from contextlib import contextmanager
from dataclasses import dataclass, field
from typing import Iterator

from .config import SearchSpec
from .model import Ad

MIGRATIONS = [
    """
    CREATE TABLE search (
        id          INTEGER PRIMARY KEY,
        name        TEXT NOT NULL UNIQUE,
        spec        TEXT NOT NULL,
        created     INTEGER NOT NULL
    );
    CREATE TABLE ad (
        id              INTEGER PRIMARY KEY,
        title           TEXT NOT NULL,
        url             TEXT NOT NULL,
        price           INTEGER,
        sort_ts         INTEGER NOT NULL,
        first_sort_ts   INTEGER NOT NULL,
        bumps           INTEGER NOT NULL DEFAULT 0,
        first_seen      INTEGER NOT NULL,
        last_seen       INTEGER NOT NULL,
        category        TEXT, location TEXT, metro TEXT,
        seller_name     TEXT, seller_link TEXT,
        seller_rating   REAL, seller_reviews INTEGER,
        is_company      INTEGER, condition TEXT,
        promoted        INTEGER, delivery INTEGER, reserved INTEGER,
        description     TEXT,
        badges          TEXT,
        images          TEXT
    );
    CREATE TABLE price_history (
        ad_id   INTEGER NOT NULL REFERENCES ad(id),
        seen_at INTEGER NOT NULL,
        price   INTEGER,
        PRIMARY KEY (ad_id, seen_at)
    );
    CREATE TABLE hit (
        search_id   INTEGER NOT NULL REFERENCES search(id) ON DELETE CASCADE,
        ad_id       INTEGER NOT NULL REFERENCES ad(id),
        first_seen  INTEGER NOT NULL,
        rejected    TEXT,
        notified_at INTEGER,
        notified_price INTEGER,
        PRIMARY KEY (search_id, ad_id)
    );
    CREATE INDEX hit_pending ON hit(search_id, notified_at);
    CREATE TABLE scan (
        id          INTEGER PRIMARY KEY,
        search_id   INTEGER NOT NULL REFERENCES search(id) ON DELETE CASCADE,
        started     INTEGER NOT NULL,
        finished    INTEGER,
        found       INTEGER,
        new         INTEGER,
        newest_ts   INTEGER,
        error       TEXT
    );
    """,
]

# Время поднятия дальше оценки создания больше чем на столько — объявление
# поднято, а не новое.
BUMP_SLACK_MS = 2 * 3_600_000

# Опорные точки оценки даты должны покрывать хотя бы столько времени: по
# десяти минутам выдачи номеров темп не вычислить.
ESTIMATE_MIN_SPAN_MS = 30 * 60_000
ESTIMATE_WINDOW_MS = 6 * 3_600_000
ANCHOR_FRESH_MS = 3_600_000


def now_ms() -> int:
    return int(time.time() * 1000)


@dataclass
class Changes:
    new_ads: set[int] = field(default_factory=set)
    price_changed: dict[int, tuple[int | None, int | None]] = field(default_factory=dict)
    bumped: set[int] = field(default_factory=set)


class Store:
    def __init__(self, path: str):
        self.path = path
        self._local = threading.local()
        with self.connect() as db:
            self._migrate(db)

    @contextmanager
    def connect(self) -> Iterator[sqlite3.Connection]:
        db = getattr(self._local, "db", None)
        if db is None:
            db = sqlite3.connect(self.path, timeout=30)
            db.row_factory = sqlite3.Row
            db.execute("PRAGMA journal_mode=WAL")
            db.execute("PRAGMA foreign_keys=ON")
            self._local.db = db
        try:
            yield db
            db.commit()
        except BaseException:
            db.rollback()
            raise

    @staticmethod
    def _migrate(db: sqlite3.Connection) -> None:
        version = db.execute("PRAGMA user_version").fetchone()[0]
        for number, script in enumerate(MIGRATIONS[version:], start=version + 1):
            db.executescript(script)
            db.execute(f"PRAGMA user_version = {number}")

    # --- поиски -----------------------------------------------------------

    def upsert_search(self, spec: SearchSpec) -> int:
        with self.connect() as db:
            db.execute(
                "INSERT INTO search(name, spec, created) VALUES (?, ?, ?) "
                "ON CONFLICT(name) DO UPDATE SET spec = excluded.spec",
                (spec.name, json.dumps(spec.to_dict(), ensure_ascii=False), now_ms()))
            return db.execute("SELECT id FROM search WHERE name = ?", (spec.name,)).fetchone()[0]

    def searches(self) -> list[tuple[int, SearchSpec]]:
        with self.connect() as db:
            rows = db.execute("SELECT id, spec FROM search ORDER BY id").fetchall()
        return [(r["id"], SearchSpec.from_dict(json.loads(r["spec"]))) for r in rows]

    def search(self, search_id: int) -> SearchSpec | None:
        with self.connect() as db:
            row = db.execute("SELECT spec FROM search WHERE id = ?", (search_id,)).fetchone()
        return SearchSpec.from_dict(json.loads(row["spec"])) if row else None

    def delete_search(self, search_id: int) -> None:
        with self.connect() as db:
            db.execute("DELETE FROM search WHERE id = ?", (search_id,))

    # --- проходы ----------------------------------------------------------

    def start_scan(self, search_id: int) -> int:
        with self.connect() as db:
            return db.execute("INSERT INTO scan(search_id, started) VALUES (?, ?)",
                              (search_id, now_ms())).lastrowid

    def finish_scan(self, scan_id: int, found: int, new: int, newest_ts: int | None, error: str | None = None) -> None:
        with self.connect() as db:
            db.execute("UPDATE scan SET finished = ?, found = ?, new = ?, newest_ts = ?, error = ? WHERE id = ?",
                       (now_ms(), found, new, newest_ts, error, scan_id))

    def last_newest_ts(self, search_id: int) -> int | None:
        """Самое новое время поднятия, виденное прошлыми удачными проходами."""
        with self.connect() as db:
            row = db.execute("SELECT MAX(newest_ts) FROM scan WHERE search_id = ? AND error IS NULL",
                             (search_id,)).fetchone()
        return row[0]

    def scanned_before(self, search_id: int) -> bool:
        with self.connect() as db:
            return db.execute("SELECT 1 FROM scan WHERE search_id = ? AND finished IS NOT NULL AND error IS NULL",
                              (search_id,)).fetchone() is not None

    def last_scan(self, search_id: int) -> sqlite3.Row | None:
        with self.connect() as db:
            return db.execute("SELECT * FROM scan WHERE search_id = ? ORDER BY id DESC LIMIT 1",
                              (search_id,)).fetchone()

    # --- объявления -------------------------------------------------------

    def save_ads(self, ads: list[Ad]) -> Changes:
        changes = Changes()
        seen = now_ms()
        with self.connect() as db:
            for ad in ads:
                old = db.execute("SELECT price, sort_ts FROM ad WHERE id = ?", (ad.id,)).fetchone()
                values = dict(
                    id=ad.id, title=ad.title, url=ad.url, price=ad.price, sort_ts=ad.sort_ts,
                    seen=seen, category=ad.category, location=ad.location, metro=ad.metro,
                    seller_name=ad.seller_name, seller_link=ad.seller_link,
                    seller_rating=ad.seller_rating, seller_reviews=ad.seller_reviews,
                    is_company=int(ad.is_company), condition=ad.condition,
                    promoted=int(ad.promoted), delivery=int(ad.delivery), reserved=int(ad.reserved),
                    description=ad.description,
                    badges=json.dumps(ad.badges, ensure_ascii=False),
                    images=json.dumps(ad.images[:10]),
                )
                if old is None:
                    changes.new_ads.add(ad.id)
                    db.execute("""
                        INSERT INTO ad(id, title, url, price, sort_ts, first_sort_ts, first_seen, last_seen,
                            category, location, metro, seller_name, seller_link, seller_rating, seller_reviews,
                            is_company, condition, promoted, delivery, reserved, description, badges, images)
                        VALUES (:id, :title, :url, :price, :sort_ts, :sort_ts, :seen, :seen,
                            :category, :location, :metro, :seller_name, :seller_link, :seller_rating,
                            :seller_reviews, :is_company, :condition, :promoted, :delivery, :reserved,
                            :description, :badges, :images)""", values)
                    db.execute("INSERT INTO price_history VALUES (?, ?, ?)", (ad.id, seen, ad.price))
                    continue

                bumped = ad.sort_ts > old["sort_ts"]
                if bumped:
                    changes.bumped.add(ad.id)
                if old["price"] != ad.price:
                    changes.price_changed[ad.id] = (old["price"], ad.price)
                    db.execute("INSERT OR REPLACE INTO price_history VALUES (?, ?, ?)", (ad.id, seen, ad.price))
                db.execute("""
                    UPDATE ad SET title = :title, url = :url, price = :price,
                        sort_ts = MAX(sort_ts, :sort_ts), bumps = bumps + :bumped,
                        last_seen = :seen, category = :category, location = :location, metro = :metro,
                        seller_name = :seller_name, seller_link = :seller_link,
                        seller_rating = :seller_rating, seller_reviews = :seller_reviews,
                        is_company = :is_company, condition = :condition, promoted = :promoted,
                        delivery = :delivery, reserved = :reserved, description = :description,
                        badges = :badges, images = :images
                    WHERE id = :id""", values | {"bumped": int(bumped)})
        return changes

    def record_hits(self, search_id: int, verdicts: dict[int, str | None]) -> set[int]:
        """Записывает, что поиск нашёл эти объявления; возвращает впервые найденные."""
        seen = now_ms()
        fresh: set[int] = set()
        with self.connect() as db:
            for ad_id, reason in verdicts.items():
                known = db.execute("SELECT 1 FROM hit WHERE search_id = ? AND ad_id = ?",
                                   (search_id, ad_id)).fetchone()
                if known:
                    db.execute("UPDATE hit SET rejected = ? WHERE search_id = ? AND ad_id = ?",
                               (reason, search_id, ad_id))
                else:
                    db.execute("INSERT INTO hit(search_id, ad_id, first_seen, rejected) VALUES (?, ?, ?, ?)",
                               (search_id, ad_id, seen, reason))
                    fresh.add(ad_id)
        return fresh

    def ads_for_search(self, search_id: int) -> list[Ad]:
        with self.connect() as db:
            rows = db.execute("SELECT ad.* FROM hit JOIN ad ON ad.id = hit.ad_id WHERE hit.search_id = ?",
                              (search_id,)).fetchall()
        return [Ad(
            id=r["id"], title=r["title"], url=r["url"], price=r["price"], sort_ts=r["sort_ts"],
            category=r["category"] or "", location=r["location"] or "", metro=r["metro"] or "",
            seller_name=r["seller_name"] or "", seller_link=r["seller_link"] or "",
            seller_rating=r["seller_rating"], seller_reviews=r["seller_reviews"],
            is_company=bool(r["is_company"]), condition=r["condition"] or "",
            promoted=bool(r["promoted"]), delivery=bool(r["delivery"]), reserved=bool(r["reserved"]),
            description=r["description"] or "", badges=json.loads(r["badges"] or "[]"),
            images=json.loads(r["images"] or "[]"),
        ) for r in rows]

    def mark_notified(self, search_id: int, ad_ids: list[int]) -> None:
        with self.connect() as db:
            db.executemany(
                "UPDATE hit SET notified_at = ?, notified_price = (SELECT price FROM ad WHERE id = hit.ad_id) "
                "WHERE search_id = ? AND ad_id = ?",
                [(now_ms(), search_id, ad_id) for ad_id in ad_ids])

    def pending(self, search_id: int, max_age_ms: int = 24 * 3_600_000) -> list[sqlite3.Row]:
        """Подходящие объявления, о которых ещё не сообщили.

        Помечать «отправлено» только после настоящей отправки: если Telegram
        недоступен, сообщение уйдёт на следующем проходе, а не потеряется.
        """
        with self.connect() as db:
            return db.execute("""
                SELECT ad.* FROM hit JOIN ad ON ad.id = hit.ad_id
                WHERE hit.search_id = ? AND hit.rejected IS NULL AND hit.notified_at IS NULL
                  AND hit.first_seen > ?
                ORDER BY ad.sort_ts""", (search_id, now_ms() - max_age_ms)).fetchall()

    def price_drops(self, search_id: int, percent: float) -> list[tuple[sqlite3.Row, int]]:
        """Объявления, подешевевшие с момента последнего сообщения о них."""
        with self.connect() as db:
            rows = db.execute("""
                SELECT ad.*, hit.notified_price AS was FROM hit JOIN ad ON ad.id = hit.ad_id
                WHERE hit.search_id = ? AND hit.rejected IS NULL AND hit.notified_at IS NOT NULL
                  AND ad.price IS NOT NULL AND hit.notified_price IS NOT NULL
                  AND ad.price <= hit.notified_price * (1 - ? / 100.0)""",
                              (search_id, percent)).fetchall()
        return [(r, r["was"]) for r in rows]

    def summary(self, search_id: int) -> dict:
        """Для карточки поиска: сколько собрано, сколько свежего, медиана."""
        # «Свежее» — опубликованное за сутки, а не впервые увиденное: на
        # первом проходе впервые увидено всё, и счётчик врал бы «+100».
        day_ago = now_ms() - 86_400_000
        bounds = self.creation_bounds()
        with self.connect() as db:
            rows = db.execute("""
                SELECT ad.id, ad.sort_ts, hit.rejected FROM hit JOIN ad ON ad.id = hit.ad_id
                WHERE hit.search_id = ?""", (search_id,)).fetchall()
        accepted = [r for r in rows if r["rejected"] is None]
        fresh = sum(1 for r in accepted
                    if r["sort_ts"] > day_ago and r["sort_ts"] - bounds.get(r["id"], r["sort_ts"]) <= BUMP_SLACK_MS)
        return {"total": len(rows), "accepted": len(accepted), "fresh": fresh,
                "median": self.median_price(search_id)}

    def median_price(self, search_id: int, days: float = 14) -> float | None:
        with self.connect() as db:
            prices = [r[0] for r in db.execute("""
                SELECT ad.price FROM hit JOIN ad ON ad.id = hit.ad_id
                WHERE hit.search_id = ? AND hit.rejected IS NULL AND ad.price > 0 AND ad.last_seen > ?""",
                                               (search_id, now_ms() - int(days * 86_400_000)))]
        return statistics.median(prices) if prices else None

    # --- оценка даты создания --------------------------------------------

    def creation_bounds(self) -> dict[int, int]:
        """Позже какого момента объявление точно не создано.

        Авито показывает только время последнего поднятия, а настоящую дату
        создания не отдаёт в выдаче вовсе. Зато номера объявлений выдаются по
        возрастанию: объявление с большим номером создано позже. Значит,
        объявление создано не позже, чем самое раннее время, виденное у
        любого объявления с номером не меньше его. Чем больше поисков и
        проходов в базе, тем точнее граница — и она никогда не врёт в
        сторону «новее, чем есть».
        """
        with self.connect() as db:
            rows = db.execute(
                "SELECT id, MIN(first_sort_ts, first_seen) AS t FROM ad ORDER BY id DESC").fetchall()
        bounds: dict[int, int] = {}
        running = None
        for row in rows:
            running = row["t"] if running is None else min(running, row["t"])
            bounds[row["id"]] = running
        return bounds

    def creation_estimates(self, bounds: dict[int, int]) -> dict[int, int]:
        """Примерная дата создания по номеру объявления.

        Граница из creation_bounds честная, но слабая: для объявления, которому
        неделя, она может сказать лишь «не позже вчерашнего вечера». Точнее
        работает интерполяция. Объявления, у которых граница — их собственное
        время, не поднимались, и их время — настоящая дата создания: это
        опорные точки «номер → время». Между ними дата интерполируется по
        номеру, ниже самой старой — продолжается со средним темпом выдачи
        номеров. Это оценка, а не факт, и интерфейс так её и называет; она
        никогда не бывает позже честной границы.
        """
        # Опора — объявление, которое монитор застал свежим: увидел меньше
        # чем через час после его времени, и это время ни с кем не делит.
        # Одна выдача для калибровки не годится: магазины поднимают сотни
        # объявлений одной секундой, и такие пачки с номерами из разных
        # месяцев выглядят как «созданные одновременно». Поэтому на первом
        # проходе оценки нет — только честная граница, — а по мере работы
        # монитора опор становится больше и оценка появляется сама.
        with self.connect() as db:
            rows = db.execute("""
                SELECT id, first_sort_ts AS t FROM ad
                WHERE first_seen - first_sort_ts BETWEEN 0 AND ?
                  AND first_sort_ts IN (SELECT first_sort_ts FROM ad GROUP BY first_sort_ts HAVING COUNT(*) = 1)
                ORDER BY id""", (ANCHOR_FRESH_MS,)).fetchall()
        anchors = [(r["id"], r["t"]) for r in rows if bounds.get(r["id"]) == r["t"]]

        # И только в свежей части: так темп выдачи номеров берётся по
        # последним часам, а не по разрозненным старым точкам.
        if anchors:
            newest = max(t for _, t in anchors)
            anchors = [a for a in anchors if a[1] >= newest - ESTIMATE_WINDOW_MS]
        if len(anchors) < 3 or anchors[-1][1] - anchors[0][1] < ESTIMATE_MIN_SPAN_MS:
            return dict(bounds)

        ids = [a[0] for a in anchors]
        rate = (anchors[-1][1] - anchors[0][1]) / max(1, anchors[-1][0] - anchors[0][0])  # мс на номер
        estimates: dict[int, int] = {}
        for ad_id, bound in bounds.items():
            k = bisect.bisect_left(ids, ad_id)
            if k < len(ids) and ids[k] == ad_id:
                estimate = anchors[k][1]
            elif 0 < k < len(ids):
                (i0, t0), (i1, t1) = anchors[k - 1], anchors[k]
                estimate = t0 + (t1 - t0) * (ad_id - i0) / (i1 - i0)
            elif k == 0:
                estimate = anchors[0][1] - (anchors[0][0] - ad_id) * rate
            else:
                estimate = bound
            estimates[ad_id] = int(min(bound, estimate))
        return estimates

    # --- для карты ---------------------------------------------------------

    def map_rows(self, search_id: int) -> list[dict]:
        bounds = self.creation_bounds()
        estimates = self.creation_estimates(bounds)
        with self.connect() as db:
            rows = db.execute("""
                SELECT ad.*, hit.rejected, hit.first_seen AS hit_seen FROM hit JOIN ad ON ad.id = hit.ad_id
                WHERE hit.search_id = ?""", (search_id,)).fetchall()
            history: dict[int, list] = {}
            for h in db.execute("""
                    SELECT ph.ad_id, ph.seen_at, ph.price FROM price_history ph
                    JOIN hit ON hit.ad_id = ph.ad_id AND hit.search_id = ?
                    ORDER BY ph.seen_at""", (search_id,)):
                history.setdefault(h["ad_id"], []).append([h["seen_at"], h["price"]])

        out = []
        for r in rows:
            created = bounds.get(r["id"], r["first_sort_ts"])
            out.append({
                "id": r["id"], "title": r["title"], "url": r["url"], "price": r["price"],
                "ts": r["sort_ts"], "createdBy": created,
                "createdEst": estimates.get(r["id"], created),
                "bumped": r["sort_ts"] - created > BUMP_SLACK_MS,
                "bumps": r["bumps"], "firstSeen": r["first_seen"], "lastSeen": r["last_seen"],
                "location": r["location"], "metro": r["metro"],
                "seller": r["seller_name"], "sellerLink": r["seller_link"],
                "rating": r["seller_rating"], "reviews": r["seller_reviews"],
                "company": bool(r["is_company"]), "condition": r["condition"],
                "promoted": bool(r["promoted"]), "delivery": bool(r["delivery"]),
                "reserved": bool(r["reserved"]),
                "description": (r["description"] or "")[:400],
                "badges": json.loads(r["badges"] or "[]"),
                "image": (json.loads(r["images"] or "[]") or [""])[0],
                "rejected": r["rejected"],
                "prices": history.get(r["id"], []),
            })
        return out
