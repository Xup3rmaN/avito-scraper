"""Отсев объявлений по правилам поиска.

Отсеянное не выбрасывается: оно хранится и рисуется на карте бледным, если
попросить. Правило, которое прячет половину ниши, должно быть видно, а не
действовать молча.
"""

from __future__ import annotations

import re
import time

from .config import SearchSpec
from .model import Ad

_WORD = re.compile(r"[a-zа-я0-9]+")


def normalise(text: str) -> str:
    return text.lower().replace("ё", "е")


def _words(text: str) -> list[str]:
    return _WORD.findall(normalise(text))


def _has(words: list[str], term: str) -> bool:
    """Слово или фраза из правила встречается в тексте.

    Совпадение по началу слова: «айфон» находит «айфона» и «айфоном», а
    «13» не находит «130». Фраза из нескольких слов ищется подряд.
    """
    parts = _words(term)
    if not parts:
        return True
    for i in range(len(words) - len(parts) + 1):
        if all(words[i + j].startswith(p) if not p.isdigit() else words[i + j] == p
               for j, p in enumerate(parts)):
            return True
    return False


def reject_reason(spec: SearchSpec, ad: Ad, now_ms: int | None = None) -> str | None:
    """Почему объявление не подходит, или None, если подходит."""
    now_ms = now_ms or int(time.time() * 1000)

    if spec.min_price and (ad.price is None or ad.price < spec.min_price):
        return "цена ниже минимума"
    if spec.max_price and ad.price is not None and ad.price > spec.max_price:
        return "цена выше максимума"

    title = _words(ad.title)
    for term in spec.include:
        if not _has(title, term):
            return f"в заголовке нет «{term}»"

    for term in spec.exclude:
        if _has(title, term):
            return f"в заголовке «{term}»"

    full = title + _words(ad.description)
    for term in spec.exclude_description:
        if _has(full, term):
            return f"в описании «{term}»"

    seller = normalise(ad.seller_name)
    link = ad.seller_link.lower()
    for banned in spec.seller_blacklist:
        b = normalise(banned)
        if b and (b == seller or b in link):
            return "продавец в чёрном списке"

    if spec.private_only and ad.is_company:
        return "компания"
    if spec.skip_promoted and ad.promoted:
        return "продвинуто"
    if spec.skip_reserved and ad.reserved:
        return "зарезервировано"
    if spec.max_age_hours and now_ms - ad.sort_ts > spec.max_age_hours * 3_600_000:
        return "слишком старое"
    return None
