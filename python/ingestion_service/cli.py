"""CLI entrypoint for daily Tiingo EOD bar and Finnhub/RSS news ingestion."""

from __future__ import annotations

import argparse
import json
import os
import sqlite3
import sys
from datetime import date, datetime, timedelta, timezone
from pathlib import Path

SERVICE_DIR = Path(__file__).resolve().parent
PYTHON_ROOT = SERVICE_DIR.parent
if str(PYTHON_ROOT) not in sys.path:
    sys.path.insert(0, str(PYTHON_ROOT))

from ingestion_service.market_calendar import is_last_trading_day_of_week, is_nyse_holiday, is_trading_day
from ingestion_service.news_fetcher import DEFAULT_SYMBOLS, fetch_finnhub_news, fetch_macro_rss_news, write_news_csv
from ingestion_service.tiingo_bars import fetch_tiingo_bars, write_bars_csv


def _parse_symbols(raw: str | None) -> list[str]:
    if not raw:
        return list(DEFAULT_SYMBOLS)
    return [s.strip().upper() for s in raw.split(",") if s.strip()]


def _cmd_check_trading_day(args: argparse.Namespace) -> int:
    d = date.fromisoformat(args.date)
    trading = is_trading_day(d)
    info = {
        "date": d.isoformat(),
        "is_trading_day": trading,
        "is_holiday": is_nyse_holiday(d),
        "is_last_trading_day_of_week": is_last_trading_day_of_week(d),
    }
    print(json.dumps(info))
    return 0 if trading else 10


def _cmd_fetch_bars(args: argparse.Namespace) -> int:
    ny_date = date.fromisoformat(args.date)
    symbols = _parse_symbols(args.symbols)
    api_key = os.environ.get("TIINGO_API_KEY", "")
    result = fetch_tiingo_bars(
        symbols=symbols,
        ny_date=ny_date,
        api_key=api_key,
        lookback_days=args.lookback_days,
        max_retries=args.max_retries,
        retry_delay_seconds=args.retry_delay_seconds,
    )
    if result["skipped"]:
        print(json.dumps({"status": "skipped", "date": ny_date.isoformat(), "reason": result["reason"]}))
        return 10

    written = write_bars_csv(result["rows"], Path(args.out))
    print(json.dumps({
        "status": "ok",
        "date": ny_date.isoformat(),
        "rows_written": written,
        "attempts": result["attempts"],
        "out": args.out,
    }))
    return 0


def _cmd_verify_db_bars(args: argparse.Namespace) -> int:
    ny_date = args.date
    symbols = _parse_symbols(args.symbols)
    db_path = Path(args.db)
    if not db_path.exists():
        print(f"ERROR: Database not found at '{db_path}'.", file=sys.stderr)
        return 1

    con = sqlite3.connect(f"file:{db_path}?mode=ro", uri=True)
    try:
        cur = con.cursor()
        missing = []
        for sym in symbols:
            cnt = cur.execute(
                "SELECT COUNT(*) FROM market_bars WHERE symbol = ? AND date = ?;",
                (sym, ny_date),
            ).fetchone()[0]
            if cnt == 0:
                missing.append(sym)
    finally:
        con.close()

    if missing:
        print(json.dumps({"status": "missing", "date": ny_date, "missing_symbols": missing}), file=sys.stderr)
        return 1

    print(json.dumps({"status": "ok", "date": ny_date, "symbols": symbols}))
    return 0


def _cmd_fetch_news(args: argparse.Namespace) -> int:
    ny_date = date.fromisoformat(args.date)
    from_date = ny_date - timedelta(days=max(0, args.lookback_days))
    symbols = _parse_symbols(args.symbols)
    api_key = os.environ.get("FINNHUB_API_KEY", "")
    fetch_utc = datetime.now(timezone.utc)

    items = fetch_finnhub_news(
        symbols=symbols,
        from_date=from_date,
        to_date=ny_date,
        api_key=api_key,
        fetch_utc=fetch_utc,
    )
    rss_warnings: list[str] = []
    rss_count = 0
    if str(args.enable_macro_rss).strip().lower() in ("1", "true", "yes", "on"):
        rss_items, rss_warnings = fetch_macro_rss_news(
            from_date=from_date,
            to_date=ny_date,
            fetch_utc=fetch_utc,
            symbols=symbols,
        )
        rss_count = len(rss_items)
        items.extend(rss_items)

    written = write_news_csv(items, Path(args.out))
    print(json.dumps({
        "status": "ok",
        "from_date": from_date.isoformat(),
        "to_date": ny_date.isoformat(),
        "rows_written": written,
        "rss_items": rss_count,
        "warnings": rss_warnings,
        "out": args.out,
    }))
    return 0


def main() -> int:
    parser = argparse.ArgumentParser(description="Multi-Agent-Trade daily ingestion CLI")
    sub = parser.add_subparsers(dest="command", required=True)

    p_chk = sub.add_parser("check-trading-day")
    p_chk.add_argument("--date", required=True)
    p_chk.set_defaults(func=_cmd_check_trading_day)

    p_bars = sub.add_parser("fetch-bars")
    p_bars.add_argument("--date", required=True)
    p_bars.add_argument("--out", required=True)
    p_bars.add_argument("--symbols", default=",".join(DEFAULT_SYMBOLS))
    p_bars.add_argument("--lookback-days", type=int, default=10)
    p_bars.add_argument("--max-retries", type=int, default=3)
    p_bars.add_argument("--retry-delay-seconds", type=float, default=300.0)
    p_bars.set_defaults(func=_cmd_fetch_bars)

    p_ver = sub.add_parser("verify-db-bars")
    p_ver.add_argument("--db", required=True)
    p_ver.add_argument("--date", required=True)
    p_ver.add_argument("--symbols", default=",".join(DEFAULT_SYMBOLS))
    p_ver.set_defaults(func=_cmd_verify_db_bars)

    p_news = sub.add_parser("fetch-news")
    p_news.add_argument("--date", required=True)
    p_news.add_argument("--out", required=True)
    p_news.add_argument("--symbols", default=",".join(DEFAULT_SYMBOLS))
    p_news.add_argument("--lookback-days", type=int, default=3)
    p_news.add_argument("--enable-macro-rss", default="1")
    p_news.set_defaults(func=_cmd_fetch_news)

    args = parser.parse_args()
    try:
        return int(args.func(args))
    except Exception as exc:
        msg = str(exc)
        for env_name in ("TIINGO_API_KEY", "FINNHUB_API_KEY", "LLM_API_KEY"):
            val = os.environ.get(env_name, "")
            if val:
                msg = msg.replace(val, "[REDACTED]")
        print(f"ERROR: {msg}", file=sys.stderr)
        return 1


if __name__ == "__main__":
    raise SystemExit(main())
