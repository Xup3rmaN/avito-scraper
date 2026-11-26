"""Запросы к Авито.

Что выяснилось на живом сайте и на чём построен клиент:

* Обычный ``requests`` и Chrome-отпечаток curl_cffi получают 429 сразу —
  файрвол смотрит на TLS-отпечаток. Safari и Firefox проходят.
* После примерно десятка быстрых запросов одной сессии приходит 439
  («слишком часто»). Блок висит на куках сессии: новая сессия с другим
  отпечатком с того же IP снова получает 200. Поэтому на блок клиент
  отвечает сменой сессии и отпечатка, а не простым ожиданием.
* Если блок не снимается и этим, значит, забанен IP: тут помогает только
  пауза или смена IP у мобильного прокси.
"""

from __future__ import annotations

import logging
import random
import threading
import time
from typing import Callable
from urllib.parse import parse_qsl, quote_plus, urlencode, urlparse, urlunparse

from curl_cffi import requests

from .config import SearchSpec, Settings
from .model import Ad
from .parser import BASE, Page, looks_blocked, parse_page

log = logging.getLogger(__name__)

BLOCK_CODES = {403, 429, 439}
SORT_BY_DATE = "104"


class Blocked(RuntimeError):
    pass


class AvitoClient:
    def __init__(self, settings: Settings):
        self.settings = settings
        self._fingerprint = 0
        self._session: requests.Session | None = None
        self._last_request = 0.0
        # Монитор и веб-интерфейс ходят в сеть из разных потоков; запросы
        # должны идти строго по очереди, иначе паузы между ними теряют смысл.
        self._lock = threading.Lock()

    # --- сессия -----------------------------------------------------------

    def _new_session(self) -> requests.Session:
        fingerprints = self.settings.fingerprints
        name = fingerprints[self._fingerprint % len(fingerprints)]
        session = requests.Session(impersonate=name, timeout=30)
        if self.settings.proxy:
            session.proxies = {"http": self.settings.proxy, "https": self.settings.proxy}
        session.headers.update({"Accept-Language": "ru-RU,ru;q=0.9"})
        log.debug("новая сессия, отпечаток %s", name)
        return session

    def _rotate(self) -> None:
        self._fingerprint += 1
        if self._session is not None:
            self._session.close()
        self._session = None

    def _change_ip(self) -> None:
        if not self.settings.proxy_change_url:
            return
        try:
            requests.get(self.settings.proxy_change_url, timeout=30)
            log.info("попросили прокси сменить IP")
            time.sleep(10)
        except Exception as e:  # noqa: BLE001 — смена IP не должна ронять сбор
            log.warning("не удалось сменить IP: %s", e)

    def _pace(self) -> None:
        low, high = self.settings.request_delay
        wait = self._last_request + random.uniform(low, high) - time.monotonic()
        if wait > 0:
            time.sleep(wait)

    # --- запросы ----------------------------------------------------------

    def fetch(self, url: str, attempts: int = 5) -> str:
        with self._lock:
            for attempt in range(attempts):
                self._pace()
                if self._session is None:
                    self._session = self._new_session()
                try:
                    response = self._session.get(url)
                except Exception as e:  # noqa: BLE001 — сеть, таймауты, прокси
                    log.warning("ошибка сети: %s", e)
                    self._last_request = time.monotonic()
                    self._rotate()
                    time.sleep(5 * (attempt + 1))
                    continue
                self._last_request = time.monotonic()

                if response.status_code == 200 and not looks_blocked(response.text):
                    return response.text

                log.warning("Авито ответил %s (попытка %d)", response.status_code, attempt + 1)
                self._rotate()
                # Первая смена отпечатка — почти всегда сразу. Дальше это
                # уже бан по IP, и долбить его каждые несколько секунд —
                # верный способ продлить.
                if attempt >= 1:
                    self._change_ip()
                    time.sleep(min(600, 30 * 2 ** (attempt - 1)))

            raise Blocked(f"Авито не пускает после {attempts} попыток: {url}")

    def fetch_page(self, url: str) -> tuple[Page, str]:
        """Страница выдачи и адрес, на котором она в итоге нашлась.

        Поиск без категории Авито перенаправляет внутри страницы, и
        следующие страницы нужно просить уже у нового адреса: у исходного
        вторая страница пуста.
        """
        for _ in range(3):
            page = parse_page(self.fetch(url))
            if not page.redirect:
                return page, url
            log.debug("редирект на %s", page.redirect)
            url = page.redirect
        return Page(), url

    def search(self, spec: SearchSpec, since_ts: int | None = None, max_pages: int | None = None,
               on_page: Callable[[list[Ad]], None] | None = None) -> list[Ad]:
        """Объявления поиска, от новых к старым.

        ``since_ts`` — самое новое время, виденное в прошлый проход: листание
        прекращается, как только страница целиком ушла за него. Так потолок
        страниц тратится на свежее, а не на уже собранный архив.
        """
        max_pages = max_pages or spec.pages
        url = build_url(spec)
        found: dict[int, Ad] = {}

        for number in range(1, max_pages + 1):
            if number == 1:
                page, final = self.fetch_page(url)
                if final != url:
                    # Редирект мог потерять цену и сортировку — вернуть их.
                    url = merge_query(final, price_params(spec) | {"s": SORT_BY_DATE}, keep_existing=True)
            else:
                page, _ = self.fetch_page(with_page(url, number))

            for ad in page.ads:
                found.setdefault(ad.id, ad)
            log.info("%s: страница %d, объявлений %d", spec.name, number, len(page.ads))
            if on_page and page.ads:
                on_page(page.ads)

            if not page.ads or not page.next_url:
                break
            if since_ts and min(a.sort_ts for a in page.ads) < since_ts:
                break

        return sorted(found.values(), key=lambda a: a.sort_ts, reverse=True)


def build_url(spec: SearchSpec) -> str:
    if spec.url:
        url = spec.url
    else:
        url = f"{BASE}/{spec.region or 'rossiya'}?q={quote_plus(spec.query)}"

    return merge_query(url, {"s": SORT_BY_DATE} | price_params(spec), keep_existing=bool(spec.url))


def price_params(spec: SearchSpec) -> dict[str, str]:
    params = {}
    if spec.min_price:
        params["pmin"] = str(spec.min_price)
    if spec.max_price:
        params["pmax"] = str(spec.max_price)
    return params


def with_page(url: str, number: int) -> str:
    return merge_query(url, {"p": str(number)})


def merge_query(url: str, params: dict[str, str], keep_existing: bool = False) -> str:
    parts = urlparse(url)
    query = dict(parse_qsl(parts.query, keep_blank_values=True))
    for key, value in params.items():
        if keep_existing and key in query:
            continue
        query[key] = value
    return urlunparse(parts._replace(query=urlencode(query)))
