"""Проходы по поискам и уведомления."""

from __future__ import annotations

import json
import logging
import random
import threading
import time
from dataclasses import dataclass

from .client import AvitoClient, Blocked
from .config import SearchSpec, Settings
from .filters import reject_reason
from .notify import Telegram, format_ad
from .storage import Changes, Store

log = logging.getLogger(__name__)


@dataclass
class Status:
    """Что сейчас происходит — для веб-интерфейса."""
    scanning: str | None = None
    last_error: str | None = None
    next_round_at: float | None = None


class Monitor:
    def __init__(self, settings: Settings, store: Store):
        self.settings = settings
        self.store = store
        self.client = AvitoClient(settings)
        self.telegram = Telegram(settings.telegram_token, settings.telegram_chat_id)
        self.status = Status()
        self._wake = threading.Event()
        self._stop = threading.Event()

    def scan(self, search_id: int, spec: SearchSpec) -> int:
        """Один проход поиска. Возвращает число впервые найденных подходящих."""
        first = not self.store.scanned_before(search_id)
        since = self.store.last_newest_ts(search_id)
        scan_id = self.store.start_scan(search_id)
        self.status.scanning = spec.name

        changes = Changes()
        verdicts: dict[int, str | None] = {}
        fresh: set[int] = set()

        # Каждую страницу — сразу в базу: карта во время сбора растёт
        # пачками, а не появляется целиком в конце.
        def on_page(page_ads):
            c = self.store.save_ads(page_ads)
            changes.price_changed.update(c.price_changed)
            changes.bumped |= c.bumped
            page_verdicts = {ad.id: reject_reason(spec, ad) for ad in page_ads}
            verdicts.update(page_verdicts)
            fresh.update(self.store.record_hits(search_id, page_verdicts))

        try:
            ads = self.client.search(spec, since_ts=since, on_page=on_page)
        except Blocked as e:
            self.store.finish_scan(scan_id, 0, 0, None, error=str(e))
            self.status.last_error = str(e)
            raise
        finally:
            self.status.scanning = None

        fresh_ok = [i for i in fresh if verdicts[i] is None]
        newest = max((a.sort_ts for a in ads), default=None)
        self.store.finish_scan(scan_id, len(ads), len(fresh_ok), newest)
        self.status.last_error = None

        log.info("%s: собрано %d, новых подходящих %d, подешевело %d, поднято %d",
                 spec.name, len(ads), len(fresh_ok), len(changes.price_changed), len(changes.bumped))

        if first and not self.settings.notify_first_scan:
            # Первый проход — это архив, а не новости.
            self.store.mark_notified(search_id, fresh_ok)
        else:
            self._notify(search_id, spec)
        return len(fresh_ok)

    def refilter(self, search_id: int, spec: SearchSpec) -> None:
        """Применить изменившиеся правила к уже собранному — без запросов к Авито.

        Объявления, которые новое правило впервые пропустило, не считаются
        новостью: они не появились, просто правило стало мягче.
        """
        ads = self.store.ads_for_search(search_id)
        verdicts = {ad.id: reject_reason(spec, ad) for ad in ads}
        before = {r["id"] for r in self.store.pending(search_id)}
        self.store.record_hits(search_id, verdicts)
        newly_pending = [r["id"] for r in self.store.pending(search_id) if r["id"] not in before]
        self.store.mark_notified(search_id, newly_pending)

    def _notify(self, search_id: int, spec: SearchSpec) -> None:
        if not (spec.notify and self.telegram.enabled):
            return
        median = self.store.median_price(search_id)

        sent = []
        for row in self.store.pending(search_id):
            if self.telegram.send_ad(format_ad(row, spec.name, median), _first_image(row)):
                sent.append(row["id"])
            time.sleep(0.5)
        self.store.mark_notified(search_id, sent)

        drops = []
        for row, was in self.store.price_drops(search_id, spec.price_drop_percent):
            if self.telegram.send_ad(format_ad(row, spec.name, median, was=was), _first_image(row)):
                drops.append(row["id"])
            time.sleep(0.5)
        self.store.mark_notified(search_id, drops)

    def scan_all(self) -> None:
        for search_id, spec in self.store.searches():
            if self._stop.is_set():
                return
            try:
                self.scan(search_id, spec)
            except Blocked as e:
                log.error("%s", e)
                return  # IP в бане — остальные поиски получат то же самое
            except Exception:
                log.exception("ошибка в поиске %s", spec.name)

    def run_forever(self) -> None:
        while not self._stop.is_set():
            self.scan_all()
            # Разброс интервала: ровно каждые 10 минут — тоже отпечаток.
            delay = self.settings.interval_minutes * 60 * random.uniform(0.85, 1.15)
            self.status.next_round_at = time.time() + delay
            log.info("следующий проход через %.1f мин", delay / 60)
            self._wake.wait(delay)
            self._wake.clear()

    def wake(self) -> None:
        self._wake.set()

    def stop(self) -> None:
        self._stop.set()
        self._wake.set()

    def scan_all_in_background(self) -> None:
        threading.Thread(target=self.scan_all, daemon=True).start()

    def scan_in_background(self, search_id: int) -> None:
        spec = self.store.search(search_id)
        if spec is None:
            return

        def work():
            try:
                self.scan(search_id, spec)
            except Exception as e:  # noqa: BLE001
                log.error("%s: %s", spec.name, e)

        threading.Thread(target=work, daemon=True).start()


def _first_image(row) -> str | None:
    images = json.loads(row["images"] or "[]")
    return images[0] if images else None
