from pathlib import Path

import pytest

from avito_scraper.client import build_url, with_page
from avito_scraper.config import SearchSpec
from avito_scraper.filters import reject_reason
from avito_scraper.model import Ad
from avito_scraper.parser import looks_blocked, parse_page
from avito_scraper.storage import Store

FIXTURES = Path(__file__).parent / "fixtures"


def page(name):
    return (FIXTURES / name).read_text(encoding="utf-8")


def ad(id=1, title="iPhone 13, 128 ГБ", price=20000, ts=1_000_000, **kw):
    return Ad(id=id, title=title, url=f"https://www.avito.ru/x_{id}", price=price, sort_ts=ts, **kw)


# --- разбор ------------------------------------------------------------------

def test_parses_catalog_items():
    result = parse_page(page("catalog.html"))
    assert [a.id for a in result.ads] == [1000000001, 1000000002, 1000000003]
    assert result.total == 2557
    assert result.next_url == "https://www.avito.ru/moskva/x?p=2"

    first, company = result.ads[0], result.ads[1]
    assert first.price == 16350
    assert first.sort_ts == 1791583374000
    assert first.url == "https://www.avito.ru/moskva/telefony/demo_1000000001"
    assert first.condition == "Удовлетворительное"
    assert "Авито Гарантия" in first.badges
    assert first.images and first.images[0].startswith("https://")

    assert company.is_company
    assert company.promoted
    assert company.seller_name == "Продавец 2"
    assert company.seller_rating == 4.9
    assert company.seller_reviews == 2517
    assert company.metro.startswith("Шоссе Энтузиастов")


def test_redirect_is_reported_not_followed():
    result = parse_page(page("redirect.html"))
    assert result.ads == []
    assert result.redirect == "https://www.avito.ru/moskva/telefony/iphone_13?context=abc&s=104"


def test_firewall_page_is_detected():
    assert looks_blocked("<html><div class='firewall-title'>Доступ ограничен: проблема с IP</div></html>")
    assert not looks_blocked(page("catalog.html"))


def test_garbage_gives_empty_page():
    assert parse_page("<html>nothing here</html>").ads == []


# --- адреса ------------------------------------------------------------------

def test_url_from_keywords_sorts_by_date_and_applies_price():
    url = build_url(SearchSpec(name="x", query="iphone 13", region="moskva", min_price=100, max_price=900))
    assert url.startswith("https://www.avito.ru/moskva?")
    assert "q=iphone+13" in url and "s=104" in url and "pmin=100" in url and "pmax=900" in url


def test_url_given_by_user_keeps_its_own_sort():
    url = build_url(SearchSpec(name="x", url="https://www.avito.ru/moskva/velosipedy?q=stels&s=1"))
    assert "s=1" in url and "s=104" not in url


def test_page_number_replaces_previous():
    assert with_page(with_page("https://www.avito.ru/a?q=1", 2), 3).count("p=") == 1


# --- фильтры -----------------------------------------------------------------

def spec(**kw):
    return SearchSpec(name="x", query="q", **kw)


def test_include_matches_word_forms_but_not_longer_numbers():
    s = spec(include=["айфон 13"])
    assert reject_reason(s, ad(title="Продам айфона 13 128")) is None
    assert reject_reason(s, ad(title="Айфон 130")) is not None


def test_exclude_checks_title_only():
    s = spec(exclude=["чехол"])
    assert reject_reason(s, ad(title="Чехол для iPhone 13")) == "в заголовке «чехол»"
    assert reject_reason(s, ad(description="чехол в подарок")) is None


def test_exclude_description_handles_yo():
    s = spec(exclude_description=["на запчасти", "плёнка"])
    assert reject_reason(s, ad(description="пленка поклеена")) == "в описании «плёнка»"
    assert reject_reason(s, ad(description="Продаю на запчасти")) == "в описании «на запчасти»"


@pytest.mark.parametrize("kw, ad_kw, reason", [
    ({"max_price": 10000}, {"price": 20000}, "цена выше максимума"),
    ({"min_price": 30000}, {"price": 20000}, "цена ниже минимума"),
    ({"private_only": True}, {"is_company": True}, "компания"),
    ({"skip_promoted": True}, {"promoted": True}, "продвинуто"),
    ({"seller_blacklist": ["Apple Sfera"]}, {"seller_name": "apple sfera"}, "продавец в чёрном списке"),
])
def test_rules(kw, ad_kw, reason):
    assert reject_reason(spec(**kw), ad(**ad_kw)) == reason


def test_max_age():
    s = spec(max_age_hours=1)
    assert reject_reason(s, ad(ts=0), now_ms=2 * 3_600_000) == "слишком старое"
    assert reject_reason(s, ad(ts=0), now_ms=1_000) is None


# --- хранилище ---------------------------------------------------------------

@pytest.fixture
def store(tmp_path):
    return Store(str(tmp_path / "t.db"))


def test_price_change_and_bump_are_tracked(store):
    first = store.save_ads([ad(price=20000, ts=1000)])
    assert first.new_ads == {1}

    second = store.save_ads([ad(price=18000, ts=5000)])
    assert second.price_changed == {1: (20000, 18000)}
    assert second.bumped == {1}


def test_hits_report_only_first_sighting(store):
    sid = store.upsert_search(spec())
    store.save_ads([ad(1), ad(2)])
    assert store.record_hits(sid, {1: None, 2: "компания"}) == {1, 2}
    assert store.record_hits(sid, {1: None, 2: None}) == set()


def test_notified_only_after_marking_and_price_drop_noticed(store):
    sid = store.upsert_search(spec())
    store.save_ads([ad(1, price=20000)])
    store.record_hits(sid, {1: None})
    assert [r["id"] for r in store.pending(sid)] == [1]

    store.mark_notified(sid, [1])
    assert store.pending(sid) == []

    store.save_ads([ad(1, price=18000)])
    drops = store.price_drops(sid, percent=5)
    assert [(r["id"], was) for r, was in drops] == [(1, 20000)]


def test_rejected_hits_are_not_notified(store):
    sid = store.upsert_search(spec())
    store.save_ads([ad(1)])
    store.record_hits(sid, {1: "компания"})
    assert store.pending(sid) == []


def test_creation_bound_comes_from_newer_ids(store):
    # Объявление 100 поднято только что, но объявление 200 с бо́льшим
    # номером видели ещё в момент 5000 — значит, 100 создано не позже 5000.
    store.save_ads([ad(100, ts=90_000_000), ad(200, ts=5000), ad(300, ts=80_000_000)])
    bounds = store.creation_bounds()
    assert bounds[300] <= 80_000_000
    assert bounds[200] == 5000
    assert bounds[100] == 5000

    sid = store.upsert_search(spec())
    store.record_hits(sid, {100: None, 200: None, 300: None})
    rows = {r["id"]: r for r in store.map_rows(sid)}
    assert rows[100]["bumped"] and not rows[200]["bumped"]


def test_migrations_are_idempotent(tmp_path):
    path = str(tmp_path / "t.db")
    Store(path)
    Store(path)


def test_creation_estimate_interpolates_and_extrapolates_by_id(store):
    hour = 3_600_000
    # Три неподнятых объявления: номер растёт на 1000 в час.
    store.save_ads([ad(10_000, ts=10 * hour), ad(11_000, ts=11 * hour), ad(12_000, ts=12 * hour),
                    # Поднятое только что, но по номеру — между первыми двумя…
                    ad(10_500, ts=int(12.5 * hour)),
                    # …и ещё одно, старше всех опорных на 5 часов.
                    ad(5_000, ts=int(12.7 * hour))])
    # Монитор застал опорные объявления свежими.
    with store.connect() as db:
        db.execute("UPDATE ad SET first_seen = first_sort_ts + 60000 WHERE id IN (10000, 11000, 12000)")
    bounds = store.creation_bounds()
    est = store.creation_estimates(bounds)
    assert est[10_500] == int(10.5 * hour)
    assert est[5_000] == 5 * hour
    assert all(est[i] <= bounds[i] for i in bounds)


def test_refilter_applies_new_rules_without_announcing(store, tmp_path):
    from avito_scraper.config import Settings
    from avito_scraper.monitor import Monitor
    sid = store.upsert_search(spec(exclude=["чехол"]))
    store.save_ads([ad(1, title="Чехол iPhone 13")])
    store.record_hits(sid, {1: "в заголовке «чехол»"})

    Monitor(Settings(db=str(tmp_path / "x.db")), store).refilter(sid, spec())
    assert store.map_rows(sid)[0]["rejected"] is None
    assert store.pending(sid) == []


def test_no_estimate_from_mass_bump(store):
    # Пачка, поднятая одной секундой, не опора: оценка совпадает с границей.
    store.save_ads([ad(i, ts=5000) for i in (100, 200, 300)])
    with store.connect() as db:
        db.execute("UPDATE ad SET first_seen = first_sort_ts + 1")
    bounds = store.creation_bounds()
    assert store.creation_estimates(bounds) == bounds
