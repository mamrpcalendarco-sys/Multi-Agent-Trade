"""Tests for daily ingestion service: market calendar, Tiingo retries/holiday skip, Finnhub & RSS news."""

from __future__ import annotations

import csv
import sys
from datetime import date, datetime, timezone
from pathlib import Path
from typing import Any

import pytest

PYTHON_ROOT = Path(__file__).resolve().parents[2]
if str(PYTHON_ROOT) not in sys.path:
    sys.path.insert(0, str(PYTHON_ROOT))

from ingestion_service.market_calendar import (
    is_last_trading_day_of_week,
    is_nyse_holiday,
    is_trading_day,
    market_close_utc_iso,
)
from ingestion_service.news_fetcher import (
    fetch_finnhub_news,
    fetch_macro_rss_news,
    normalize_available_at,
    parse_rss_or_atom_xml,
    write_news_csv,
)
from ingestion_service.tiingo_bars import fetch_tiingo_bars


class _FakeResponse:
    def __init__(self, status_code: int, json_data: Any = None, text: str = "") -> None:
        self.status_code = status_code
        self._json = json_data
        self.text = text

    def json(self) -> Any:
        return self._json


class _FakeSession:
    def __init__(self, handler) -> None:
        self._handler = handler
        self.calls: list[tuple[str, dict[str, Any]]] = []

    def get(self, url: str, **kwargs: Any) -> _FakeResponse:
        self.calls.append((url, kwargs))
        return self._handler(url, kwargs)


def test_nyse_calendar_holidays_and_good_friday_thursday_close() -> None:
    # Good Friday 2026-04-03 is a holiday; Holy Thursday 2026-04-02 is last trading day of that week.
    assert is_nyse_holiday(date(2026, 4, 3)) is True
    assert is_trading_day(date(2026, 4, 3)) is False
    assert is_last_trading_day_of_week(date(2026, 4, 2)) is True
    # Regular Thursday 2026-04-09 is NOT last trading day of week; Friday 2026-04-10 is.
    assert is_last_trading_day_of_week(date(2026, 4, 9)) is False
    assert is_last_trading_day_of_week(date(2026, 4, 10)) is True

    # Observed July 3, 2026 (Saturday July 4 -> Friday July 3 closed, Thursday July 2 is last trading day)
    assert is_nyse_holiday(date(2026, 7, 3)) is True
    assert is_last_trading_day_of_week(date(2026, 7, 2)) is True

    # Other key holidays & special closures
    assert is_nyse_holiday(date(2026, 1, 1)) is True
    assert is_nyse_holiday(date(2026, 1, 19)) is True  # MLK
    assert is_nyse_holiday(date(2026, 6, 19)) is True  # Juneteenth
    assert is_nyse_holiday(date(2026, 11, 26)) is True  # Thanksgiving
    assert is_nyse_holiday(date(2026, 12, 25)) is True  # Christmas
    assert is_nyse_holiday(date(2025, 1, 9)) is True  # Carter mourning

    # DST market close UTC conversion
    assert market_close_utc_iso(date(2026, 1, 5)) == "2026-01-05T21:00:00Z"  # EST
    assert market_close_utc_iso(date(2026, 7, 6)) == "2026-07-06T20:00:00Z"  # EDT


def test_tiingo_skips_holiday_without_http_and_retries_until_complete() -> None:
    calls_made = 0

    def _never_called(url: str, kwargs: dict[str, Any]) -> _FakeResponse:
        nonlocal calls_made
        calls_made += 1
        return _FakeResponse(500, text="should not be called")

    skip_res = fetch_tiingo_bars(
        ["SPY", "TLT", "GLD", "EFA"],
        date(2026, 4, 3),  # Good Friday
        api_key="tiingo-secret-123",
        session=_FakeSession(_never_called),
    )
    assert skip_res["skipped"] is True
    assert skip_res["attempts"] == 0
    assert calls_made == 0

    # Simulate today's bar arriving on attempt 3 for SPY while others ready on attempt 1.
    attempt_counter: dict[str, int] = {}
    sleeps: list[float] = []

    def _late_spy(url: str, kwargs: dict[str, Any]) -> _FakeResponse:
        assert kwargs["headers"]["Authorization"] == "Token tiingo-secret-123"
        sym = url.split("/")[-2]
        attempt_counter[sym] = attempt_counter.get(sym, 0) + 1
        rows = [{
            "date": "2026-04-01T00:00:00.000Z",
            "open": 100.0, "high": 101.0, "low": 99.0, "close": 100.5, "volume": 1000, "adjClose": 100.5,
        }]
        if sym != "SPY" or attempt_counter[sym] >= 3:
            rows.append({
                "date": "2026-04-02T00:00:00.000Z",
                "open": 100.5, "high": 102.0, "low": 100.0, "close": 101.5, "volume": 1200, "adjClose": 101.5,
            })
        return _FakeResponse(200, json_data=rows)

    res = fetch_tiingo_bars(
        ["SPY", "TLT"],
        date(2026, 4, 2),
        api_key="tiingo-secret-123",
        max_retries=3,
        retry_delay_seconds=5.0,
        session=_FakeSession(_late_spy),
        sleep_fn=sleeps.append,
    )
    assert res["skipped"] is False
    assert res["attempts"] == 3
    assert sleeps == [5.0, 5.0]
    assert len(res["rows"]) == 4

    # Fails loudly (redacting key) when still missing after max_retries
    def _always_missing(url: str, kwargs: dict[str, Any]) -> _FakeResponse:
        return _FakeResponse(200, json_data=[])

    with pytest.raises(RuntimeError, match="still missing"):
        fetch_tiingo_bars(
            ["SPY"],
            date(2026, 4, 2),
            api_key="tiingo-secret-999",
            max_retries=2,
            retry_delay_seconds=0.0,
            session=_FakeSession(_always_missing),
            sleep_fn=lambda _: None,
        )


def test_finnhub_and_rss_news_enforce_max_published_or_fetch_utc_and_csv_schema(tmp_path: Path) -> None:
    # Earlier published_at must NEVER be backdated before fetch_utc.
    pub_early = datetime(2026, 4, 2, 14, 0, 0, tzinfo=timezone.utc)
    fetch_now = datetime(2026, 4, 2, 23, 30, 0, tzinfo=timezone.utc)
    pub_future = datetime(2026, 4, 3, 1, 0, 0, tzinfo=timezone.utc)
    assert normalize_available_at(pub_early, fetch_now) == "2026-04-02T23:30:00Z"
    assert normalize_available_at(pub_future, fetch_now) == "2026-04-03T01:00:00Z"

    secret_fh = "fh-super-secret-xyz"

    def _fh_handler(url: str, kwargs: dict[str, Any]) -> _FakeResponse:
        assert kwargs["headers"]["X-Finnhub-Token"] == secret_fh
        if url.endswith("/news"):
            return _FakeResponse(200, json_data=[
                {
                    "id": 1001,
                    "datetime": int(pub_early.timestamp()),
                    "source": "Reuters",
                    "headline": "Fed signals steady <b>rates</b>",
                    "summary": "Treasury yields held steady.",
                    "url": "https://example.com/fed",
                },
                {
                    # Outside date window -> excluded
                    "id": 9999,
                    "datetime": int(datetime(2026, 3, 1, 12, 0, 0, tzinfo=timezone.utc).timestamp()),
                    "source": "Old",
                    "headline": "Old headline",
                    "summary": "Old summary",
                },
            ])
        sym = kwargs["params"]["symbol"]
        return _FakeResponse(200, json_data=[
            {
                # Same article ID returned for both SPY and TLT -> must merge symbols on CSV write!
                "id": 2002,
                "datetime": int(datetime(2026, 4, 2, 18, 0, 0, tzinfo=timezone.utc).timestamp()),
                "source": "CNBC",
                "headline": f"ETF flows update ({sym})",
                "summary": "Balanced institutional demand.",
                "url": "https://example.com/etf",
            }
        ])

    items = fetch_finnhub_news(
        ["SPY", "TLT", "GLD", "EFA"],
        date(2026, 4, 1),
        date(2026, 4, 2),
        api_key=secret_fh,
        fetch_utc=fetch_now,
        session=_FakeSession(_fh_handler),
    )
    assert len(items) == 5  # 1 general + 4 per-symbol
    assert all(r.available_at == "2026-04-02T23:30:00Z" for r in items)

    # RSS 2.0 + Atom parsing
    rss_xml = """<?xml version="1.0" encoding="UTF-8"?>
    <rss version="2.0"><channel><title>Fed</title>
      <item>
        <title>FOMC Statement</title>
        <description><![CDATA[<p>Policy rate unchanged.</p>]]></description>
        <pubDate>Thu, 02 Apr 2026 18:00:00 GMT</pubDate>
        <link>https://www.federalreserve.gov/newsevents/pressreleases/test.htm</link>
        <guid>fed-guid-1</guid>
      </item>
    </channel></rss>"""
    atom_xml = """<?xml version="1.0" encoding="UTF-8"?>
    <feed xmlns="http://www.w3.org/2005/Atom">
      <entry>
        <id>bls-entry-1</id>
        <title>CPI Release</title>
        <summary>Headline inflation flat.</summary>
        <updated>2026-04-02T12:30:00Z</updated>
        <link href="https://www.bls.gov/cpi/test.htm"/>
      </entry>
    </feed>"""

    rss_items = parse_rss_or_atom_xml("fed", rss_xml, ("SPY", "TLT", "GLD", "EFA"), date(2026, 4, 1), date(2026, 4, 2), fetch_now)
    atom_items = parse_rss_or_atom_xml("bls", atom_xml, ("SPY", "TLT", "GLD", "EFA"), date(2026, 4, 1), date(2026, 4, 2), fetch_now)
    assert len(rss_items) == 1 and rss_items[0].published_at == "2026-04-02T18:00:00Z" and rss_items[0].available_at == "2026-04-02T23:30:00Z"
    assert len(atom_items) == 1 and atom_items[0].published_at == "2026-04-02T12:30:00Z" and atom_items[0].available_at == "2026-04-02T23:30:00Z"

    # Graceful RSS degradation when one feed returns HTTP 503
    def _rss_handler(url: str, kwargs: dict[str, Any]) -> _FakeResponse:
        if "broken" in url:
            return _FakeResponse(503, text="unavailable")
        return _FakeResponse(200, text=rss_xml)

    fetched_rss, warnings = fetch_macro_rss_news(
        date(2026, 4, 1), date(2026, 4, 2), fetch_now,
        feeds={"fed": "https://ok.example/rss", "broken": "https://broken.example/rss"},
        session=_FakeSession(_rss_handler),
    )
    assert len(fetched_rss) == 1
    assert len(warnings) == 1 and "broken" in warnings[0]

    # Write CSV and verify exact CsvNewsDataProvider header (no content_hash) & symbol merging
    out_csv = tmp_path / "news.csv"
    written = write_news_csv(items + rss_items + atom_items, out_csv)
    assert written == 4  # 1001, 2002 (merged 4 symbols), fed-guid-1, bls-entry-1
    with out_csv.open(encoding="utf-8") as f:
        rows = list(csv.reader(f))
    assert rows[0] == ["id", "published_at", "available_at", "source", "symbols", "title", "content", "url"]
    assert "content_hash" not in rows[0]
    by_id = {r[0]: r for r in rows[1:]}
    assert by_id["finnhub:2002"][4] == "EFA;GLD;SPY;TLT"
    assert by_id["finnhub:1001"][5] == "Fed signals steady rates"
    assert secret_fh not in out_csv.read_text(encoding="utf-8")
