"""Daily news fetcher: Finnhub (free tier) + optional official Fed/BLS/Treasury RSS feeds.

Enforces strict UTC timestamps with available_at = max(published_at, fetch_utc)
(never backdates availability before actual fetch time).
"""

from __future__ import annotations

import csv
import hashlib
import html
import re
import xml.etree.ElementTree as ET
from dataclasses import dataclass
from datetime import date, datetime, timezone
from email.utils import parsedate_to_datetime
from pathlib import Path
from typing import Any

import requests

DEFAULT_SYMBOLS: tuple[str, ...] = ("SPY", "TLT", "GLD", "EFA")
DEFAULT_MACRO_RSS_FEEDS: dict[str, str] = {
    "fed": "https://www.federalreserve.gov/feeds/press_all.xml",
    "bls": "https://www.bls.gov/feed/bls_latest.rss",
    "treasury": "https://home.treasury.gov/rss/press-releases",
}

_HTML_TAG_RE = re.compile(r"<[^>]+>")


@dataclass(frozen=True)
class NewsRecord:
    id: str
    published_at: str
    available_at: str
    source: str
    symbols: tuple[str, ...]
    title: str
    content: str
    url: str


def _redact(text: str, secret: str) -> str:
    return text.replace(secret, "[REDACTED]") if secret else text


def _clean_text(raw: str | None) -> str:
    if not raw:
        return ""
    stripped = html.unescape(_HTML_TAG_RE.sub(" ", raw))
    return re.sub(r"\s+", " ", stripped).strip()


def _require_utc(dt: datetime, label: str) -> datetime:
    if dt.tzinfo is None:
        raise ValueError(f"{label} must be timezone-aware UTC.")
    return dt.astimezone(timezone.utc)


def _format_utc(dt: datetime) -> str:
    return _require_utc(dt, "timestamp").strftime("%Y-%m-%dT%H:%M:%SZ")


def normalize_available_at(published_at_utc: datetime, fetch_utc: datetime) -> str:
    """Returns canonical UTC ISO-8601 timestamp equal to max(published_at, fetch_utc)."""
    pub = _require_utc(published_at_utc, "published_at_utc")
    fet = _require_utc(fetch_utc, "fetch_utc")
    return _format_utc(max(pub, fet))


def _parse_feed_datetime(raw: str | None) -> datetime | None:
    if not raw or not raw.strip():
        return None
    text = raw.strip()
    # Try ISO-8601 first
    iso_candidate = text[:-1] + "+00:00" if text.endswith("Z") else text
    try:
        dt = datetime.fromisoformat(iso_candidate)
        if dt.tzinfo is not None:
            return dt.astimezone(timezone.utc)
    except ValueError:
        pass
    # Fallback RFC-2822 (RSS pubDate)
    try:
        dt = parsedate_to_datetime(text)
        if dt.tzinfo is not None:
            return dt.astimezone(timezone.utc)
    except (TypeError, ValueError):
        pass
    return None


def _short_hash(text: str) -> str:
    return hashlib.sha256(text.encode("utf-8")).hexdigest()[:16]


def fetch_finnhub_news(
    symbols: list[str] | tuple[str, ...],
    from_date: date,
    to_date: date,
    api_key: str,
    fetch_utc: datetime,
    session: Any | None = None,
) -> list[NewsRecord]:
    """Fetches Finnhub general macro news + per-ETF company news with strict UTC timestamps."""
    cleaned_key = (api_key or "").strip()
    if not cleaned_key:
        raise ValueError("FINNHUB_API_KEY is required.")
    if from_date > to_date:
        raise ValueError("from_date cannot be after to_date.")

    norm_symbols = tuple(sorted({s.strip().upper() for s in symbols if s.strip()}))
    fetch_dt = _require_utc(fetch_utc, "fetch_utc")
    http = session or requests.Session()
    headers = {"X-Finnhub-Token": cleaned_key}
    records: list[NewsRecord] = []

    def _convert(items: Any, tag_symbols: tuple[str, ...]) -> None:
        if not isinstance(items, list):
            return
        for item in items:
            if not isinstance(item, dict):
                continue
            epoch = item.get("datetime")
            if epoch is None:
                continue
            try:
                pub_dt = datetime.fromtimestamp(float(epoch), tz=timezone.utc)
            except (TypeError, ValueError, OSError):
                continue
            if not (from_date <= pub_dt.date() <= to_date):
                continue

            title = _clean_text(item.get("headline") or item.get("title"))
            if not title:
                continue
            content = _clean_text(item.get("summary") or item.get("content")) or title
            url = (item.get("url") or "").strip()
            raw_source = _clean_text(item.get("source")) or "unknown"
            item_id = item.get("id")
            rec_id = f"finnhub:{item_id}" if item_id is not None and str(item_id).strip() else f"finnhub:{_short_hash(url or title)}"

            records.append(NewsRecord(
                id=rec_id,
                published_at=_format_utc(pub_dt),
                available_at=normalize_available_at(pub_dt, fetch_dt),
                source=f"finnhub:{raw_source}",
                symbols=tag_symbols,
                title=title,
                content=content,
                url=url,
            ))

    # 1. General market / US macro news tagged to all universe symbols
    try:
        resp = http.get(
            "https://finnhub.io/api/v1/news",
            headers=headers,
            params={"category": "general"},
            timeout=30,
        )
    except Exception as exc:
        raise RuntimeError(f"Finnhub general news request failed: {_redact(str(exc), cleaned_key)}") from exc
    if resp.status_code != 200:
        raise RuntimeError(
            f"Finnhub general news returned HTTP {resp.status_code}: {_redact((resp.text or '')[:200], cleaned_key)}"
        )
    _convert(resp.json(), norm_symbols)

    # 2. Per-ETF company news
    for sym in norm_symbols:
        try:
            resp = http.get(
                "https://finnhub.io/api/v1/company-news",
                headers=headers,
                params={"symbol": sym, "from": from_date.isoformat(), "to": to_date.isoformat()},
                timeout=30,
            )
        except Exception as exc:
            raise RuntimeError(f"Finnhub company-news request failed for {sym}: {_redact(str(exc), cleaned_key)}") from exc
        if resp.status_code != 200:
            raise RuntimeError(
                f"Finnhub company-news returned HTTP {resp.status_code} for {sym}: "
                f"{_redact((resp.text or '')[:200], cleaned_key)}"
            )
        _convert(resp.json(), (sym,))

    return records


def parse_rss_or_atom_xml(
    feed_name: str,
    xml_text: str,
    symbols: tuple[str, ...],
    from_date: date,
    to_date: date,
    fetch_utc: datetime,
) -> list[NewsRecord]:
    """Parses RSS 2.0 or Atom XML into NewsRecord entries with strict UTC timestamps."""
    fetch_dt = _require_utc(fetch_utc, "fetch_utc")
    root = ET.fromstring(xml_text)
    norm_symbols = tuple(sorted({s.strip().upper() for s in symbols if s.strip()}))
    results: list[NewsRecord] = []

    def _local_tag(elem: ET.Element) -> str:
        return elem.tag.split("}", 1)[-1].lower()

    def _child_text(parent: ET.Element, *names: str) -> str:
        wanted = {n.lower() for n in names}
        for child in parent:
            if _local_tag(child) in wanted and child.text:
                return child.text.strip()
        return ""

    def _child_link(parent: ET.Element) -> str:
        for child in parent:
            if _local_tag(child) == "link":
                href = (child.attrib.get("href") or "").strip()
                if href:
                    return href
                if child.text and child.text.strip():
                    return child.text.strip()
        return ""

    for elem in root.iter():
        tag = _local_tag(elem)
        if tag not in ("item", "entry"):
            continue
        raw_dt = _child_text(elem, "pubDate", "published", "updated", "date")
        pub_dt = _parse_feed_datetime(raw_dt)
        if pub_dt is None or not (from_date <= pub_dt.date() <= to_date):
            continue
        title = _clean_text(_child_text(elem, "title"))
        if not title:
            continue
        content = _clean_text(_child_text(elem, "description", "summary", "content")) or title
        url = _child_link(elem)
        guid = _child_text(elem, "guid", "id") or url or f"{title}|{pub_dt.isoformat()}"
        rec_id = f"rss:{feed_name}:{_short_hash(guid)}"

        results.append(NewsRecord(
            id=rec_id,
            published_at=_format_utc(pub_dt),
            available_at=normalize_available_at(pub_dt, fetch_dt),
            source=f"rss:{feed_name}",
            symbols=norm_symbols,
            title=title,
            content=content,
            url=url,
        ))

    return results


def fetch_macro_rss_news(
    from_date: date,
    to_date: date,
    fetch_utc: datetime,
    symbols: list[str] | tuple[str, ...] = DEFAULT_SYMBOLS,
    feeds: dict[str, str] | None = None,
    session: Any | None = None,
) -> tuple[list[NewsRecord], list[str]]:
    """Fetches official zero-cost Fed/BLS/Treasury RSS feeds. Individual feed failures warn cleanly."""
    http = session or requests.Session()
    target_feeds = feeds if feeds is not None else DEFAULT_MACRO_RSS_FEEDS
    norm_symbols = tuple(sorted({s.strip().upper() for s in symbols if s.strip()}))
    records: list[NewsRecord] = []
    warnings: list[str] = []

    for name, url in target_feeds.items():
        try:
            resp = http.get(url, timeout=20, headers={"User-Agent": "Multi-Agent-Trade-Research/1.0"})
            if resp.status_code != 200:
                warnings.append(f"RSS feed '{name}' returned HTTP {resp.status_code}; skipped.")
                continue
            parsed = parse_rss_or_atom_xml(name, resp.text, norm_symbols, from_date, to_date, fetch_utc)
            records.extend(parsed)
        except Exception as exc:
            warnings.append(f"RSS feed '{name}' failed ({exc.__class__.__name__}: {exc}); skipped.")

    return records, warnings


def deduplicate_news(items: list[NewsRecord]) -> list[NewsRecord]:
    """Deduplicates news records by (id, available_at), merging symbols deterministically."""
    merged: dict[tuple[str, str], NewsRecord] = {}
    for item in items:
        key = (item.id, item.available_at)
        existing = merged.get(key)
        if existing is None:
            merged[key] = item
        else:
            combined_syms = tuple(sorted(set(existing.symbols) | set(item.symbols)))
            merged[key] = NewsRecord(
                id=existing.id,
                published_at=existing.published_at,
                available_at=existing.available_at,
                source=existing.source,
                symbols=combined_syms,
                title=existing.title,
                content=existing.content if len(existing.content) >= len(item.content) else item.content,
                url=existing.url or item.url,
            )

    return [merged[k] for k in sorted(merged.keys())]


def write_news_csv(items: list[NewsRecord], csv_path: Path) -> int:
    """Writes CsvNewsDataProvider-compatible RFC-4180 CSV (no content_hash column)."""
    deduped = deduplicate_news(items)
    csv_path.parent.mkdir(parents=True, exist_ok=True)
    with csv_path.open("w", newline="", encoding="utf-8") as f:
        writer = csv.writer(f, lineterminator="\n")
        writer.writerow(["id", "published_at", "available_at", "source", "symbols", "title", "content", "url"])
        for r in deduped:
            writer.writerow([
                r.id,
                r.published_at,
                r.available_at,
                r.source,
                ";".join(r.symbols),
                r.title,
                r.content,
                r.url,
            ])
    return len(deduped)
