"""Tiingo EOD daily bar fetcher with NYSE holiday skipping, retries, and CSV export."""

from __future__ import annotations

import csv
import time
from datetime import date, timedelta
from decimal import Decimal
from pathlib import Path
from typing import Any, Callable

import requests

from .market_calendar import is_trading_day, market_close_utc_iso

DEFAULT_SYMBOLS: tuple[str, ...] = ("SPY", "TLT", "GLD", "EFA")
SOURCE_LABEL = "tiingo_eod"


def _fmt_dec(val: object) -> str:
    return format(Decimal(str(val)), "f")


def _redact(text: str, secret: str) -> str:
    return text.replace(secret, "[REDACTED]") if secret else text


def _validate_bar_invariants(symbol: str, bar_date: str, row: dict[str, Any]) -> tuple[str, str, str, str, int, str]:
    o_d = Decimal(str(row["open"]))
    h_d = Decimal(str(row["high"]))
    l_d = Decimal(str(row["low"]))
    c_d = Decimal(str(row["close"]))
    adj_d = Decimal(str(row["adjClose"]))
    vol = int(row["volume"])

    if o_d <= 0 or h_d <= 0 or l_d <= 0 or c_d <= 0 or adj_d <= 0:
        raise ValueError(f"Non-positive OHLC/adjusted_close price for {symbol} on {bar_date}.")
    if vol < 0:
        raise ValueError(f"Negative volume ({vol}) for {symbol} on {bar_date}.")
    if h_d < max(o_d, c_d):
        raise ValueError(f"High ({h_d}) < max(open={o_d}, close={c_d}) for {symbol} on {bar_date}.")
    if l_d > min(o_d, c_d):
        raise ValueError(f"Low ({l_d}) > min(open={o_d}, close={c_d}) for {symbol} on {bar_date}.")

    return format(o_d, "f"), format(h_d, "f"), format(l_d, "f"), format(c_d, "f"), vol, format(adj_d, "f")


def fetch_tiingo_bars(
    symbols: list[str] | tuple[str, ...],
    ny_date: date,
    api_key: str,
    lookback_days: int = 10,
    max_retries: int = 3,
    retry_delay_seconds: float = 300.0,
    session: Any | None = None,
    sleep_fn: Callable[[float], None] = time.sleep,
) -> dict[str, Any]:
    """Fetches Tiingo EOD daily bars covering [ny_date - lookback_days, ny_date].

    Skips immediately (without HTTP calls) on weekends/NYSE holidays.
    On normal trading days, retries up to ``max_retries`` attempts until every
    requested symbol has a bar for ``ny_date``.
    """
    norm_symbols = [s.strip().upper() for s in symbols if s.strip()]
    if not norm_symbols:
        raise ValueError("symbols must be non-empty.")

    if not is_trading_day(ny_date):
        return {
            "skipped": True,
            "reason": f"{ny_date.isoformat()} is not an NYSE trading day.",
            "date": ny_date.isoformat(),
            "rows": [],
            "attempts": 0,
        }

    cleaned_key = (api_key or "").strip()
    if not cleaned_key:
        raise ValueError("TIINGO_API_KEY is required.")

    start_date = (ny_date - timedelta(days=max(0, lookback_days))).isoformat()
    end_date = ny_date.isoformat()
    http = session or requests.Session()
    headers = {
        "Content-Type": "application/json",
        "Authorization": f"Token {cleaned_key}",
    }

    last_missing: list[str] = list(norm_symbols)
    collected_rows: dict[tuple[str, str], tuple[str, str, str, str, str, str, int, str, str, str]] = {}

    for attempt in range(1, max(1, max_retries) + 1):
        present_for_date: set[str] = set()
        errors: list[str] = []

        for sym in norm_symbols:
            url = f"https://api.tiingo.com/tiingo/daily/{sym}/prices"
            params = {"startDate": start_date, "endDate": end_date, "format": "json"}
            try:
                resp = http.get(url, headers=headers, params=params, timeout=60)
            except Exception as exc:
                errors.append(f"{sym}: {_redact(str(exc), cleaned_key)}")
                continue

            if resp.status_code != 200:
                preview = _redact((resp.text or "")[:200], cleaned_key)
                errors.append(f"{sym}: HTTP {resp.status_code} ({preview})")
                continue

            payload = resp.json()
            if not isinstance(payload, list):
                errors.append(f"{sym}: unexpected JSON payload type")
                continue

            for item in payload:
                bar_date_str = str(item.get("date", ""))[:10]
                if not bar_date_str:
                    continue
                bar_d = date.fromisoformat(bar_date_str)
                o_s, h_s, l_s, c_s, vol, adj_s = _validate_bar_invariants(sym, bar_date_str, item)
                avail = market_close_utc_iso(bar_d)
                collected_rows[(bar_date_str, sym)] = (sym, bar_date_str, o_s, h_s, l_s, c_s, vol, adj_s, avail, SOURCE_LABEL)
                if bar_date_str == end_date:
                    present_for_date.add(sym)

        last_missing = [s for s in norm_symbols if s not in present_for_date]
        if not last_missing and not errors:
            rows_sorted = [collected_rows[k] for k in sorted(collected_rows.keys())]
            return {
                "skipped": False,
                "reason": None,
                "date": end_date,
                "rows": rows_sorted,
                "attempts": attempt,
            }

        if attempt < max_retries:
            sleep_fn(retry_delay_seconds)
        elif errors:
            raise RuntimeError(
                f"Tiingo EOD fetch failed for {end_date} after {attempt} attempt(s). "
                f"Missing={last_missing}; errors={'; '.join(errors)}"
            )

    raise RuntimeError(
        f"Tiingo EOD data for {end_date} still missing symbol(s) {last_missing} "
        f"after {max(1, max_retries)} attempt(s)."
    )


def write_bars_csv(rows: list[tuple[str, str, str, str, str, str, int, str, str, str]], csv_path: Path) -> int:
    csv_path.parent.mkdir(parents=True, exist_ok=True)
    with csv_path.open("w", newline="", encoding="utf-8") as f:
        writer = csv.writer(f, lineterminator="\n")
        writer.writerow(["symbol", "date", "open", "high", "low", "close", "volume", "adjusted_close", "available_at", "source"])
        for row in rows:
            writer.writerow(row)
    return len(rows)
