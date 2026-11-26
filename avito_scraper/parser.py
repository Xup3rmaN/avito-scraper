"""Разбор страницы выдачи Авито.

Страница — React-приложение, и всё, что оно показывает, приезжает внутри
неё одним JSON: ``<script type="mime/invalid" data-mfe-state="true">``.
Старые версии сайта клали данные в ``window.__initialData__`` строкой,
закодированной через encodeURIComponent; этот вариант оставлен запасным.

Каталог ищется рекурсивным спуском, а не по жёсткому пути
``loaderData.data.catalog.items``: структура меняется несколько раз в год,
а словарь с ключом ``catalog`` и списком ``items`` внутри переживает эти
перестройки.
"""

from __future__ import annotations

import html
import json
import re
from dataclasses import dataclass, field
from typing import Any, Iterator
from urllib.parse import unquote, urljoin

from .model import Ad

BASE = "https://www.avito.ru"

_MFE_STATE = re.compile(r"<script[^>]*data-mfe-state[^>]*>(.*?)</script>", re.S)
_INITIAL_DATA = re.compile(r'window\.__initialData__\s*=\s*"(.*?)"\s*;?\s*</script>', re.S)


@dataclass
class Page:
    ads: list[Ad] = field(default_factory=list)
    # Поисковый запрос без категории Авито отвечает не редиректом HTTP, а
    # страницей, внутри которой сказано «на самом деле ищи вот здесь». Без
    # перехода по этой ссылке выдача пуста.
    redirect: str | None = None
    total: int | None = None
    next_url: str | None = None


def parse_page(text: str) -> Page:
    state = _load_state(text)
    if state is None:
        return Page()

    data = _find(state, lambda d: "loaderData" in d)
    data = (data or {}).get("loaderData", {}).get("data", state)

    if isinstance(data, dict) and data.get("redirected") and data.get("url"):
        return Page(redirect=urljoin(BASE, data["url"]))

    catalog = _find(state, lambda d: isinstance(d.get("catalog"), dict)
                    and isinstance(d["catalog"].get("items"), list))
    if catalog is None:
        return Page()

    items = catalog["catalog"]["items"]
    pager = catalog["catalog"].get("pager") or {}
    next_url = pager.get("next")

    return Page(
        ads=[ad for raw in items if (ad := parse_item(raw)) is not None],
        total=catalog.get("count") or catalog.get("totalCount"),
        next_url=urljoin(BASE, next_url) if next_url else None,
    )


def looks_blocked(text: str) -> bool:
    """Страница-заглушка файрвола вместо выдачи."""
    head = text[:30000]
    return ("firewall" in head and "data-mfe-state" not in text) or "Доступ ограничен" in head


def _load_state(text: str) -> Any | None:
    if m := _MFE_STATE.search(text):
        try:
            return json.loads(html.unescape(m.group(1)))
        except json.JSONDecodeError:
            pass
    if m := _INITIAL_DATA.search(text):
        try:
            return json.loads(unquote(m.group(1)))
        except json.JSONDecodeError:
            pass
    return None


def _walk(node: Any, depth: int = 0) -> Iterator[dict]:
    if depth > 12:
        return
    if isinstance(node, dict):
        yield node
        for value in node.values():
            yield from _walk(value, depth + 1)
    elif isinstance(node, list):
        for value in node:
            yield from _walk(value, depth + 1)


def _find(node: Any, predicate) -> dict | None:
    return next((d for d in _walk(node) if predicate(d)), None)


def _steps(raw: dict) -> dict[str, dict]:
    """Компоненты карточки (``iva``) по имени: seller-info, badgebar, geo…"""
    found: dict[str, dict] = {}
    for steps in (raw.get("iva") or {}).values():
        for step in steps or []:
            name = (step.get("componentData") or {}).get("component")
            if name and name not in found:
                found[name] = step.get("payload") or {}
    return found


def _badges(payload: dict | None) -> list[str]:
    return [b["title"] for b in (payload or {}).get("badges", []) if b.get("title")]


def parse_item(raw: dict) -> Ad | None:
    if raw.get("type", "item") != "item" or not raw.get("id") or not raw.get("sortTimeStamp"):
        return None

    steps = _steps(raw)
    seller = steps.get("seller-info") or {}
    rating = seller.get("rating") or raw.get("rating") or {}
    price = (raw.get("priceDetailed") or {}).get("value")

    geo = (steps.get("geo") or {}).get("geoForItems") or raw.get("geo") or {}
    refs = geo.get("geoReferences") or []
    metro = ""
    if refs:
        metro = (refs[0].get("content") or "") + (refs[0].get("after") or "")

    images = []
    for image in raw.get("images") or []:
        best = image.get("636x636") or image.get("472x472") or next(iter(image.values()), None)
        if best:
            images.append(best)

    return Ad(
        id=int(raw["id"]),
        title=raw.get("title") or "",
        url=urljoin(BASE, (raw.get("urlPath") or "").split("?")[0]),
        price=int(price) if isinstance(price, (int, float)) else None,
        sort_ts=int(raw["sortTimeStamp"]),
        category=(raw.get("category") or {}).get("name") or "",
        location=(raw.get("location") or {}).get("name")
        or (raw.get("addressDetailed") or {}).get("locationName") or "",
        metro=metro.strip(),
        seller_name=(seller.get("profile") or {}).get("title") or "",
        seller_link=urljoin(BASE, ((seller.get("profile") or {}).get("link") or "").split("?")[0])
        if (seller.get("profile") or {}).get("link") else "",
        seller_rating=rating.get("score"),
        seller_reviews=_count(rating.get("summary")),
        is_company=(steps.get("text") or {}).get("value") == "Компания",
        condition=(steps.get("auto-params") or {}).get("text") or "",
        promoted=bool((steps.get("vas") or {}).get("vas")),
        delivery="delivery" in steps or bool((raw.get("contacts") or {}).get("delivery")),
        reserved=bool(raw.get("isReserved")),
        description=(steps.get("description") or {}).get("description") or "",
        badges=_badges(steps.get("badgebar")) + _badges(steps.get("seller-badgebar")),
        images=images,
    )


def _count(summary: str | None) -> int | None:
    """«2 517 отзывов» → 2517."""
    if not summary:
        return None
    digits = re.sub(r"\D", "", summary.split("отз")[0])
    return int(digits) if digits else None
