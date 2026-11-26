"""Сообщения в Telegram через Bot API."""

from __future__ import annotations

import html
import json
import logging
import time
from typing import Mapping

from curl_cffi import requests

log = logging.getLogger(__name__)


def money(value: int | float | None) -> str:
    return "без цены" if value is None else f"{int(value):,}".replace(",", " ") + " ₽"


def ago(ms: int, now: int | None = None) -> str:
    minutes = ((now or int(time.time() * 1000)) - ms) / 60000
    if minutes < 1:
        return "только что"
    if minutes < 60:
        return f"{int(minutes)} мин назад"
    if minutes < 48 * 60:
        return f"{int(minutes // 60)} ч назад"
    return f"{int(minutes // 1440)} дн назад"


def format_ad(ad: Mapping, search_name: str, median: float | None, was: int | None = None) -> str:
    e = html.escape
    lines = [f"<b>{e(ad['title'])}</b>"]

    price = money(ad["price"])
    if was is not None:
        price = f"<s>{money(was)}</s> → {price}  📉"
    if median and ad["price"]:
        delta = (ad["price"] / median - 1) * 100
        price += f"  ({delta:+.0f}% к медиане)"
    lines.append("💰 " + price)

    seller = []
    if ad["seller_rating"]:
        seller.append(f"⭐ {ad['seller_rating']:g}")
    if ad["seller_reviews"]:
        seller.append(f"{ad['seller_reviews']} отз.")
    if ad["seller_name"]:
        seller.append(e(ad["seller_name"]) + (" (компания)" if ad["is_company"] else ""))
    if seller:
        lines.append(" · ".join(seller))

    place = ", ".join(p for p in (ad["location"], ad["metro"]) if p)
    if place:
        lines.append("📍 " + e(place))
    if ad["condition"]:
        lines.append("🔧 " + e(ad["condition"]))
    lines.append(f"🕒 {ago(ad['sort_ts'])} · {e(search_name)}")
    lines.append(f'<a href="{e(ad["url"])}">Открыть на Авито</a>')
    return "\n".join(lines)


class Telegram:
    def __init__(self, token: str, chat_id: str):
        self.token = token
        self.chat_id = chat_id

    @property
    def enabled(self) -> bool:
        return bool(self.token and self.chat_id)

    def _call(self, method: str, payload: dict) -> bool:
        url = f"https://api.telegram.org/bot{self.token}/{method}"
        for _ in range(3):
            try:
                response = requests.post(url, json=payload, timeout=30)
            except Exception as e:  # noqa: BLE001
                log.warning("Telegram недоступен: %s", e)
                return False
            if response.status_code == 429:
                # Telegram сам говорит, сколько ждать.
                retry = json.loads(response.text).get("parameters", {}).get("retry_after", 5)
                time.sleep(retry + 1)
                continue
            if response.status_code != 200:
                log.warning("Telegram %s: %s", response.status_code, response.text[:200])
                return False
            return True
        return False

    def send_ad(self, text: str, image: str | None) -> bool:
        if image:
            if self._call("sendPhoto", {"chat_id": self.chat_id, "photo": image,
                                        "caption": text, "parse_mode": "HTML"}):
                return True
        return self._call("sendMessage", {"chat_id": self.chat_id, "text": text, "parse_mode": "HTML",
                                          "disable_web_page_preview": True})
