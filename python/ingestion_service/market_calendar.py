"""Deterministic US NYSE holiday and trading-day calendar (mirrors UsMarketCalendar.cs)."""

from __future__ import annotations

from datetime import date, datetime, time, timedelta, timezone
from zoneinfo import ZoneInfo

NY_TZ = ZoneInfo("America/New_York")

SPECIAL_CLOSURES: frozenset[date] = frozenset({
    date(2018, 12, 5),  # National Day of Mourning (George H.W. Bush)
    date(2025, 1, 9),   # National Day of Mourning (Jimmy Carter)
})


def _easter_sunday(year: int) -> date:
    a = year % 19
    b = year // 100
    c = year % 100
    d_val = b // 4
    e = b % 4
    f = (b + 8) // 25
    g = (b - f + 1) // 3
    h = (19 * a + b - d_val - g + 15) % 30
    i = c // 4
    k = c % 4
    l_val = (32 + 2 * e + 2 * i - h - k) % 7
    m = (a + 11 * h + 22 * l_val) // 451
    month = (h + l_val - 7 * m + 114) // 31
    day = ((h + l_val - 7 * m + 114) % 31) + 1
    return date(year, month, day)


def _observed_date(d: date) -> date:
    if d.weekday() == 5:  # Saturday -> Friday
        return d - timedelta(days=1)
    if d.weekday() == 6:  # Sunday -> Monday
        return d + timedelta(days=1)
    return d


def _nth_weekday_of_month(year: int, month: int, weekday: int, n: int) -> date:
    first = date(year, month, 1)
    offset = (weekday - first.weekday()) % 7
    return first + timedelta(days=offset + 7 * (n - 1))


def _last_weekday_of_month(year: int, month: int, weekday: int) -> date:
    nxt = date(year + 1, 1, 1) if month == 12 else date(year, month + 1, 1)
    last = nxt - timedelta(days=1)
    offset = (last.weekday() - weekday) % 7
    return last - timedelta(days=offset)


def is_nyse_holiday(d: date) -> bool:
    if d in SPECIAL_CLOSURES:
        return True

    y = d.year
    # New Year's Day (Sun -> Mon; Sat is NOT observed on preceding Dec 31 by NYSE)
    ny = date(y, 1, 1)
    if ny.weekday() == 6 and d == ny + timedelta(days=1):
        return True
    if ny.weekday() < 5 and d == ny:
        return True

    if d == _nth_weekday_of_month(y, 1, 0, 3):  # MLK Day
        return True
    if d == _nth_weekday_of_month(y, 2, 0, 3):  # Presidents' Day
        return True
    if d == _easter_sunday(y) - timedelta(days=2):  # Good Friday
        return True
    if d == _last_weekday_of_month(y, 5, 0):  # Memorial Day
        return True
    if y >= 2022 and d == _observed_date(date(y, 6, 19)):  # Juneteenth
        return True
    if d == _observed_date(date(y, 7, 4)):  # Independence Day
        return True
    if d == _nth_weekday_of_month(y, 9, 0, 1):  # Labor Day
        return True
    if d == _nth_weekday_of_month(y, 11, 3, 4):  # Thanksgiving
        return True
    if d == _observed_date(date(y, 12, 25)):  # Christmas
        return True

    return False


def is_trading_day(d: date) -> bool:
    return d.weekday() < 5 and not is_nyse_holiday(d)


def is_last_trading_day_of_week(d: date) -> bool:
    if not is_trading_day(d):
        return False
    nxt = d + timedelta(days=1)
    while nxt.weekday() < 5:
        if is_trading_day(nxt):
            return False
        nxt += timedelta(days=1)
    return True


def ny_today(now_utc: datetime | None = None) -> date:
    dt = now_utc or datetime.now(timezone.utc)
    if dt.tzinfo is None:
        raise ValueError("now_utc must be timezone-aware.")
    return dt.astimezone(NY_TZ).date()


def market_close_utc_iso(d: date) -> str:
    dt_ny = datetime.combine(d, time(16, 0, 0), tzinfo=NY_TZ)
    return dt_ny.astimezone(timezone.utc).strftime("%Y-%m-%dT%H:%M:%SZ")
