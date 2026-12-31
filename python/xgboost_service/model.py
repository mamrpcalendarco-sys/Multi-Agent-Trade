"""Point-in-time walk-forward XGBoost classifier with strict purging and embargo.

Hard rules:
- Features at index i use ONLY bars[0..i] (strictly backward-looking).
- Training indices i for inference index t MUST satisfy:
      feature_warmup <= i <= t - horizon_days - embargo_days
  guaranteeing no training label [i, i + horizon_days] overlaps or touches the embargo window.
- Hyperparameters are fixed and pre-specified; NO tuning is performed on test periods.
"""

from __future__ import annotations

from dataclasses import dataclass
from typing import Any

import numpy as np
from xgboost import XGBClassifier

STRATEGY_VERSION = "a2-xgboost-h5-v1"
DEFAULT_HORIZON_DAYS = 5
DEFAULT_EMBARGO_DAYS = 5
DEFAULT_FEATURE_WARMUP = 126
DEFAULT_MIN_TRAIN_SAMPLES = 60

# Fixed, pre-specified hyperparameters — never tuned on test periods.
FIXED_XGB_PARAMS: dict[str, Any] = {
    "n_estimators": 50,
    "max_depth": 3,
    "learning_rate": 0.05,
    "subsample": 0.8,
    "colsample_bytree": 0.8,
    "random_state": 42,
    "n_jobs": 1,
    "eval_metric": "logloss",
    "tree_method": "exact",
}

FEATURE_NAMES: tuple[str, ...] = (
    "ret_1d",
    "ret_5d",
    "ret_10d",
    "ret_21d",
    "ret_63d",
    "ret_126d",
    "vol_10d",
    "vol_20d",
    "atr_20_ratio",
    "sma_20_ratio",
    "sma_50_ratio",
    "vol_ratio_20",
)


@dataclass(frozen=True)
class BarArrays:
    dates: list[str]
    open: np.ndarray
    high: np.ndarray
    low: np.ndarray
    close: np.ndarray
    volume: np.ndarray
    adjusted_close: np.ndarray


def parse_bars(raw_bars: list[dict[str, Any]]) -> BarArrays:
    if not raw_bars:
        raise ValueError("bars must be a non-empty list")

    sorted_bars = sorted(raw_bars, key=lambda b: str(b["date"]))
    dates = [str(b["date"]) for b in sorted_bars]
    if len(set(dates)) != len(dates):
        raise ValueError("bars contain duplicate dates; pass one latest-revision bar per date")

    return BarArrays(
        dates=dates,
        open=np.array([float(b["open"]) for b in sorted_bars], dtype=np.float64),
        high=np.array([float(b["high"]) for b in sorted_bars], dtype=np.float64),
        low=np.array([float(b["low"]) for b in sorted_bars], dtype=np.float64),
        close=np.array([float(b["close"]) for b in sorted_bars], dtype=np.float64),
        volume=np.array([float(b["volume"]) for b in sorted_bars], dtype=np.float64),
        adjusted_close=np.array([float(b["adjusted_close"]) for b in sorted_bars], dtype=np.float64),
    )


def compute_features_up_to(bars: BarArrays, end_index: int) -> np.ndarray:
    """Computes strictly causal feature matrix for indices 0..end_index (inclusive).

    Slice bounds ensure bars[end_index + 1:] are never read.
    """
    n = end_index + 1
    adj = bars.adjusted_close[:n]
    high = bars.high[:n]
    low = bars.low[:n]
    close = bars.close[:n]
    vol = bars.volume[:n]

    features = np.full((n, len(FEATURE_NAMES)), np.nan, dtype=np.float64)

    # Daily simple returns (causal)
    daily_ret = np.full(n, np.nan, dtype=np.float64)
    if n > 1:
        prev_adj = adj[:-1]
        daily_ret[1:] = np.where(prev_adj > 0.0, adj[1:] / np.where(prev_adj > 0.0, prev_adj, 1.0) - 1.0, np.nan)

    # True range on total-return adjusted OHLC basis (causal)
    scale = np.where(close > 0.0, adj / np.where(close > 0.0, close, 1.0), 1.0)
    adj_high = high * scale
    adj_low = low * scale
    tr = np.full(n, np.nan, dtype=np.float64)
    if n > 0:
        tr[0] = adj_high[0] - adj_low[0]
    if n > 1:
        prev_adj = adj[:-1]
        tr[1:] = np.maximum(
            adj_high[1:] - adj_low[1:],
            np.maximum(np.abs(adj_high[1:] - prev_adj), np.abs(adj_low[1:] - prev_adj)),
        )

    def fill_return(col: int, lookback: int) -> None:
        if n > lookback:
            denom = adj[:-lookback]
            features[lookback:, col] = np.where(denom > 0.0, adj[lookback:] / np.where(denom > 0.0, denom, 1.0) - 1.0, np.nan)

    fill_return(0, 1)
    fill_return(1, 5)
    fill_return(2, 10)
    fill_return(3, 21)
    fill_return(4, 63)
    fill_return(5, 126)

    for i in range(n):
        if i >= 10:
            features[i, 6] = float(np.std(daily_ret[i - 9 : i + 1], ddof=1))
        if i >= 20:
            features[i, 7] = float(np.std(daily_ret[i - 19 : i + 1], ddof=1))
            atr20 = float(np.mean(tr[i - 19 : i + 1]))
            features[i, 8] = atr20 / adj[i] if adj[i] > 0 else np.nan
        if i >= 19:
            sma20 = float(np.mean(adj[i - 19 : i + 1]))
            features[i, 9] = adj[i] / sma20 - 1.0 if sma20 > 0 else np.nan
            mean_vol20 = float(np.mean(vol[i - 19 : i + 1]))
            features[i, 11] = vol[i] / mean_vol20 if mean_vol20 > 0 else 1.0
        if i >= 49:
            sma50 = float(np.mean(adj[i - 49 : i + 1]))
            features[i, 10] = adj[i] / sma50 - 1.0 if sma50 > 0 else np.nan

    return features


def get_purged_train_indices(
    test_index: int,
    horizon_days: int = DEFAULT_HORIZON_DAYS,
    embargo_days: int = DEFAULT_EMBARGO_DAYS,
    feature_warmup: int = DEFAULT_FEATURE_WARMUP,
) -> list[int]:
    """Returns training indices satisfying strict purging and embargo.

    Every returned index i satisfies:
        feature_warmup <= i <= test_index - horizon_days - embargo_days
    so label window [i, i + horizon_days] strictly ends at least `embargo_days`
    before `test_index`.
    """
    if horizon_days <= 0:
        raise ValueError("horizon_days must be positive")
    if embargo_days < 0:
        raise ValueError("embargo_days cannot be negative")
    if feature_warmup < 0:
        raise ValueError("feature_warmup cannot be negative")

    max_train_index = test_index - horizon_days - embargo_days
    if max_train_index < feature_warmup:
        return []
    return list(range(feature_warmup, max_train_index + 1))


def predict_at_index(
    bars: BarArrays,
    test_index: int,
    horizon_days: int = DEFAULT_HORIZON_DAYS,
    embargo_days: int = DEFAULT_EMBARGO_DAYS,
    feature_warmup: int = DEFAULT_FEATURE_WARMUP,
    min_train_samples: int = DEFAULT_MIN_TRAIN_SAMPLES,
) -> tuple[str, float, int]:
    """Trains strictly on purged/embargoed history <= test_index and predicts P(ret_h > 0).

    Returns (action, probability_score, train_sample_count).
    """
    if test_index < 0 or test_index >= len(bars.dates):
        raise ValueError(f"test_index {test_index} out of bounds for {len(bars.dates)} bars")

    train_indices = get_purged_train_indices(
        test_index=test_index,
        horizon_days=horizon_days,
        embargo_days=embargo_days,
        feature_warmup=feature_warmup,
    )
    if len(train_indices) < min_train_samples or test_index < feature_warmup:
        return "FLAT", 0.0, len(train_indices)

    # Compute causal features strictly up to test_index (never reads future bars).
    features = compute_features_up_to(bars, test_index)
    adj = bars.adjusted_close[: test_index + 1]

    x_rows: list[np.ndarray] = []
    y_rows: list[int] = []
    for i in train_indices:
        row = features[i]
        if np.any(np.isnan(row)) or np.any(np.isinf(row)):
            continue
        future_adj = adj[i + horizon_days]
        current_adj = adj[i]
        if current_adj <= 0:
            continue
        label = 1 if (future_adj / current_adj - 1.0) > 0.0 else 0
        x_rows.append(row)
        y_rows.append(label)

    if len(x_rows) < min_train_samples:
        return "FLAT", 0.0, len(x_rows)

    x_test = features[test_index : test_index + 1]
    if np.any(np.isnan(x_test)) or np.any(np.isinf(x_test)):
        return "FLAT", 0.0, len(x_rows)

    x_train = np.vstack(x_rows)
    y_train = np.array(y_rows, dtype=np.int32)

    unique_classes = np.unique(y_train)
    if len(unique_classes) == 1:
        prob = 1.0 if unique_classes[0] == 1 else 0.0
        return ("LONG" if prob > 0.5 else "FLAT"), prob, len(y_train)

    model = XGBClassifier(**FIXED_XGB_PARAMS)
    model.fit(x_train, y_train)
    prob = float(model.predict_proba(x_test)[0, 1])
    prob = round(max(0.0, min(1.0, prob)), 8)
    action = "LONG" if prob > 0.5 else "FLAT"
    return action, prob, len(y_train)


def build_quant_signal(payload: dict[str, Any]) -> dict[str, Any]:
    run_id = str(payload["run_id"])
    symbol = str(payload["symbol"]).strip().upper()
    as_of = str(payload["as_of"])
    horizon_days = int(payload.get("horizon_days", DEFAULT_HORIZON_DAYS))
    embargo_days = int(payload.get("embargo_days", DEFAULT_EMBARGO_DAYS))
    feature_warmup = int(payload.get("feature_warmup", DEFAULT_FEATURE_WARMUP))
    min_train_samples = int(payload.get("min_train_samples", DEFAULT_MIN_TRAIN_SAMPLES))

    bars = parse_bars(payload["bars"])
    action, score, _train_count = predict_at_index(
        bars=bars,
        test_index=len(bars.dates) - 1,
        horizon_days=horizon_days,
        embargo_days=embargo_days,
        feature_warmup=feature_warmup,
        min_train_samples=min_train_samples,
    )

    return {
        "run_id": run_id,
        "symbol": symbol,
        "as_of": as_of,
        "action": action,
        "score": score,
        "horizon_days": horizon_days,
        "strategy_version": STRATEGY_VERSION,
    }


def build_batch_signals(payload: dict[str, Any]) -> list[dict[str, Any]]:
    """Evaluates a sequence of requested as_of dates strictly causally on one bar series."""
    symbol = str(payload["symbol"]).strip().upper()
    horizon_days = int(payload.get("horizon_days", DEFAULT_HORIZON_DAYS))
    embargo_days = int(payload.get("embargo_days", DEFAULT_EMBARGO_DAYS))
    feature_warmup = int(payload.get("feature_warmup", DEFAULT_FEATURE_WARMUP))
    min_train_samples = int(payload.get("min_train_samples", DEFAULT_MIN_TRAIN_SAMPLES))

    bars = parse_bars(payload["bars"])
    date_to_idx = {d: i for i, d in enumerate(bars.dates)}
    results: list[dict[str, Any]] = []
    for req in payload["requests"]:
        req_date = str(req["date"])
        run_id = str(req["run_id"])
        as_of = str(req["as_of"])
        if req_date not in date_to_idx:
            results.append({
                "run_id": run_id,
                "symbol": symbol,
                "as_of": as_of,
                "action": "FLAT",
                "score": 0.0,
                "horizon_days": horizon_days,
                "strategy_version": STRATEGY_VERSION,
            })
            continue

        idx = date_to_idx[req_date]
        action, score, _train_count = predict_at_index(
            bars=bars,
            test_index=idx,
            horizon_days=horizon_days,
            embargo_days=embargo_days,
            feature_warmup=feature_warmup,
            min_train_samples=min_train_samples,
        )
        results.append({
            "run_id": run_id,
            "symbol": symbol,
            "as_of": as_of,
            "action": action,
            "score": score,
            "horizon_days": horizon_days,
            "strategy_version": STRATEGY_VERSION,
        })

    return results
