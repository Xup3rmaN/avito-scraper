"""Настройки и поиски из config.toml."""

from __future__ import annotations

import tomllib
from dataclasses import asdict, dataclass, field, fields
from pathlib import Path
from typing import Any


@dataclass
class SearchSpec:
    name: str
    # Ключевые слова — или готовая ссылка на выдачу, скопированная из браузера
    # со всеми фильтрами Авито (категория, состояние, доставка…).
    query: str = ""
    url: str = ""
    region: str = "rossiya"
    min_price: int | None = None
    max_price: int | None = None
    # Все слова include должны быть в заголовке: поиск Авито нестрог и к
    # «iphone 13» подмешивает чехлы, стёкла и iPhone 12.
    include: list[str] = field(default_factory=list)
    # Ни одного слова exclude в заголовке. В описании их не ищем: «защитное
    # стекло и чехол в подарок» пишут в половине объявлений о телефонах.
    exclude: list[str] = field(default_factory=list)
    # А этих — ни в заголовке, ни в описании: «на запчасти», «icloud»…
    exclude_description: list[str] = field(default_factory=list)
    seller_blacklist: list[str] = field(default_factory=list)
    private_only: bool = False
    skip_promoted: bool = False
    skip_reserved: bool = True
    max_age_hours: float | None = None
    # Сколько страниц по 50 объявлений смотреть за один проход. На повторных
    # проходах листание останавливается раньше — как только пошли объявления,
    # уже виденные в прошлый раз.
    pages: int = 2
    notify: bool = True
    # Повторно сообщать об объявлении, если цена упала хотя бы на столько процентов.
    price_drop_percent: float = 5.0

    @classmethod
    def from_dict(cls, raw: dict[str, Any]) -> "SearchSpec":
        known = {f.name for f in fields(cls)}
        unknown = set(raw) - known
        if unknown:
            raise ValueError(f"Неизвестные поля поиска {raw.get('name')!r}: {', '.join(sorted(unknown))}")
        if not raw.get("query") and not raw.get("url"):
            raise ValueError(f"У поиска {raw.get('name')!r} нет ни query, ни url")
        return cls(**raw)

    def to_dict(self) -> dict[str, Any]:
        return asdict(self)


@dataclass
class Settings:
    db: str = "avito.db"
    interval_minutes: float = 10
    # Пауза между запросами к Авито, секунды: случайная в этих пределах.
    # Меньше ~5 секунд — и после десятка запросов приходит код 439.
    request_delay: tuple[float, float] = (6.0, 12.0)
    proxy: str = ""
    # Ссылка мобильного прокси «сменить IP», дёргается при блокировке.
    proxy_change_url: str = ""
    # Отпечатки TLS (curl_cffi), которые Авито пропускает. Chrome-отпечаток
    # на момент написания получает 429 с первого запроса.
    fingerprints: list[str] = field(default_factory=lambda: [
        "safari17_0", "firefox133", "edge101", "safari15_5"])
    telegram_token: str = ""
    telegram_chat_id: str = ""
    # На первом проходе нового поиска всё найденное — это не «новые
    # объявления», а архив. Без этого флага первый запуск шлёт сотню сообщений.
    notify_first_scan: bool = False
    host: str = "127.0.0.1"
    port: int = 8790


@dataclass
class Config:
    settings: Settings
    searches: list[SearchSpec]


def load(path: str | Path) -> Config:
    path = Path(path)
    raw = tomllib.loads(path.read_text(encoding="utf-8")) if path.exists() else {}

    known = {f.name for f in fields(Settings)}
    given = raw.get("settings", {})
    unknown = set(given) - known
    if unknown:
        raise ValueError(f"Неизвестные настройки: {', '.join(sorted(unknown))}")
    if "request_delay" in given:
        given["request_delay"] = tuple(given["request_delay"])
    settings = Settings(**given)

    # Путь к базе — относительно конфига, а не текущей папки.
    if not Path(settings.db).is_absolute():
        settings.db = str(path.parent / settings.db)

    searches = [SearchSpec.from_dict(s) for s in raw.get("search", [])]
    names = [s.name for s in searches]
    if len(names) != len(set(names)):
        raise ValueError("Имена поисков в config.toml должны быть уникальны")

    return Config(settings, searches)
