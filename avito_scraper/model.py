"""Объявление в том виде, в каком оно живёт во всём проекте."""

from __future__ import annotations

from dataclasses import dataclass, field


@dataclass
class Ad:
    id: int
    title: str
    url: str
    price: int | None
    # Время, по которому Авито сортирует «сначала новые». Это не дата создания:
    # платное поднятие и автоподнятие магазинов двигают его вперёд. Настоящая
    # дата создания оценивается отдельно (см. storage.creation_bounds).
    sort_ts: int  # мс
    category: str = ""
    location: str = ""
    metro: str = ""
    seller_name: str = ""
    seller_link: str = ""
    seller_rating: float | None = None
    seller_reviews: int | None = None
    is_company: bool = False
    condition: str = ""
    promoted: bool = False
    delivery: bool = False
    reserved: bool = False
    description: str = ""
    badges: list[str] = field(default_factory=list)
    images: list[str] = field(default_factory=list)

    @property
    def image(self) -> str:
        return self.images[0] if self.images else ""
