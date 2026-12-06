"""
Statistical models for PRUDENCE.

Everything here is deliberately conservative:
  * rows are ordered by time and validated on *later* data only (expanding-window folds), never shuffled;
  * every candidate is compared with a naive baseline, and a model is only chosen when it beats that baseline;
  * uncertainty comes from residuals measured on held-out data (split-conformal style), and the coverage of those
    intervals is itself measured on a later fold rather than assumed;
  * when data is insufficient the functions raise InsufficientData with the exact reason instead of guessing.
"""
from __future__ import annotations

import base64
import hashlib
import hmac
import io
import math
from dataclasses import dataclass

import joblib
import numpy as np
from sklearn.dummy import DummyClassifier, DummyRegressor
from sklearn.ensemble import HistGradientBoostingClassifier, HistGradientBoostingRegressor
from sklearn.inspection import permutation_importance
from sklearn.linear_model import LogisticRegression, Ridge
from sklearn.metrics import brier_score_loss, log_loss, mean_absolute_error, roc_auc_score
from sklearn.pipeline import make_pipeline
from sklearn.preprocessing import StandardScaler

MIN_ROWS = {"regression": 30, "classification": 30}
MIN_PER_CLASS = 5
MIN_SERIES = 8
# A candidate must beat the baseline by at least this much to be preferred over it.
REG_MIN_GAIN = 0.05
CLS_MIN_GAIN = 0.02


class InsufficientData(Exception):
    pass


class InvalidInput(Exception):
    pass


# ----------------------------------------------------------------------------------------------- validation


@dataclass
class Prepared:
    X: np.ndarray
    y: np.ndarray
    order: np.ndarray
    medians: np.ndarray
    imputed: int
    dropped: int


def prepare(features: list[list[float | None]], labels: list[float], timestamps: list[float], n_features: int) -> Prepared:
    if not (len(features) == len(labels) == len(timestamps)):
        raise InvalidInput("features, labels and timestamps must have the same length")
    if any(len(r) != n_features for r in features):
        raise InvalidInput(f"every row must have {n_features} values")
    X = np.array([[np.nan if v is None else float(v) for v in r] for r in features], dtype=float).reshape(len(features), n_features)
    y = np.array(labels, dtype=float)
    t = np.array(timestamps, dtype=float)
    keep = np.isfinite(y) & np.isfinite(t)
    dropped = int((~keep).sum())
    X, y, t = X[keep], y[keep], t[keep]
    X[~np.isfinite(X)] = np.nan
    with np.errstate(all="ignore"):
        medians = np.nanmedian(X, axis=0) if len(X) else np.zeros(n_features)
    medians = np.where(np.isfinite(medians), medians, 0.0)
    missing = np.isnan(X)
    imputed = int(missing.sum())
    X[missing] = np.take(medians, np.where(missing)[1])
    order = np.argsort(t, kind="stable")
    return Prepared(X[order], y[order], t[order], medians, imputed, dropped)


def folds(n: int, k: int = 3) -> list[tuple[int, int]]:
    """Expanding-window folds over the last 40% of a time-ordered dataset: (train_end, test_end) index pairs."""
    start = int(n * 0.6)
    edges = [start + round((n - start) * i / k) for i in range(k + 1)]
    return [(edges[i], edges[i + 1]) for i in range(k) if edges[i + 1] > edges[i]]


# ----------------------------------------------------------------------------------------------- regression


def _reg_candidates(n: int):
    leaf = max(5, n // 20)
    return {
        "baseline_median": lambda: DummyRegressor(strategy="median"),
        "ridge": lambda: make_pipeline(StandardScaler(), Ridge(alpha=1.0)),
        "gradient_boosting": lambda: HistGradientBoostingRegressor(max_iter=150, learning_rate=0.05, min_samples_leaf=leaf, random_state=0),
    }


def train_regression(p: Prepared, names: list[str]) -> dict:
    n = len(p.y)
    if n < MIN_ROWS["regression"]:
        raise InsufficientData(f"{n} usable examples; at least {MIN_ROWS['regression']} are needed")
    if np.any(p.y < 0):
        raise InvalidInput("durations cannot be negative")
    ylog = np.log1p(p.y)
    fs = folds(n)
    results = {}
    for name, make in _reg_candidates(n).items():
        maes, residuals = [], []
        for train_end, test_end in fs:
            m = make().fit(p.X[:train_end], ylog[:train_end])
            pred = m.predict(p.X[train_end:test_end])
            maes.append(mean_absolute_error(p.y[train_end:test_end], np.expm1(pred)))
            residuals.append(ylog[train_end:test_end] - pred)
        results[name] = {"mae": float(np.mean(maes)), "fold_mae": [float(v) for v in maes], "residuals": residuals}

    base = results["baseline_median"]["mae"]
    best = min((k for k in results if k != "baseline_median"), key=lambda k: results[k]["mae"])
    chosen = best if results[best]["mae"] <= base * (1 - REG_MIN_GAIN) else "baseline_median"

    # Interval: residual quantiles from the earlier folds; coverage checked on the last fold (not used to set them).
    res = results[chosen]["residuals"]
    calib = np.concatenate(res[:-1]) if len(res) > 1 else res[0]
    q_lo, q_hi = float(np.quantile(calib, 0.1)), float(np.quantile(calib, 0.9))
    last = res[-1]
    coverage = float(np.mean((last >= q_lo) & (last <= q_hi))) if len(last) else None
    # Final quantiles use every held-out residual.
    all_res = np.concatenate(res)
    q_lo, q_hi = float(np.quantile(all_res, 0.1)), float(np.quantile(all_res, 0.9))

    importances = _importances(_reg_candidates(n)[chosen], p, ylog, fs[-1], names, scoring="neg_mean_absolute_error") if chosen != "baseline_median" else []
    model = _reg_candidates(n)[chosen]().fit(p.X, ylog)
    return {
        "algorithm": chosen,
        "payload": {"kind": "regression", "model": model, "log": True, "q": (q_lo, q_hi), "names": names, "medians": p.medians.tolist()},
        "metrics": {
            "metric": "mae",
            "unit": "days",
            "baseline": base,
            "model": results[chosen]["mae"],
            "candidates": {k: v["mae"] for k, v in results.items()},
            "fold_mae": results[chosen]["fold_mae"],
            "skill": 1 - results[chosen]["mae"] / base if base > 0 else 0.0,
            "interval": "80%",
            "interval_coverage_last_fold": coverage,
            "folds": len(fs),
            "test_rows": int(sum(e - s for s, e in fs)),
        },
        "importances": importances,
    }


# ----------------------------------------------------------------------------------------------- classification


def _cls_candidates(n: int):
    leaf = max(5, n // 20)
    return {
        "baseline_rate": lambda: DummyClassifier(strategy="prior"),
        "logistic": lambda: make_pipeline(StandardScaler(), LogisticRegression(C=1.0, max_iter=1000)),
        "gradient_boosting": lambda: HistGradientBoostingClassifier(max_iter=150, learning_rate=0.05, min_samples_leaf=leaf, random_state=0),
    }


def _proba(m, X):
    classes = list(getattr(m, "classes_", [0, 1]))
    if 1 not in classes:
        return np.zeros(len(X))
    return m.predict_proba(X)[:, classes.index(1)]


def train_classification(p: Prepared, names: list[str]) -> dict:
    n = len(p.y)
    y = (p.y > 0.5).astype(int)
    pos, neg = int(y.sum()), int(n - y.sum())
    if n < MIN_ROWS["classification"]:
        raise InsufficientData(f"{n} usable examples; at least {MIN_ROWS['classification']} are needed")
    if pos < MIN_PER_CLASS or neg < MIN_PER_CLASS:
        raise InsufficientData(f"{pos} positive and {neg} negative examples; at least {MIN_PER_CLASS} of each are needed")
    fs = folds(n)
    results = {}
    for name, make in _cls_candidates(n).items():
        briers, aucs, losses = [], [], []
        for train_end, test_end in fs:
            ytr = y[:train_end]
            yte = y[train_end:test_end]
            if len(set(ytr)) < 2:
                m = DummyClassifier(strategy="prior").fit(p.X[:train_end], ytr)
            else:
                m = make().fit(p.X[:train_end], ytr)
            pr = np.clip(_proba(m, p.X[train_end:test_end]), 1e-6, 1 - 1e-6)
            briers.append(brier_score_loss(yte, pr))
            losses.append(log_loss(yte, pr, labels=[0, 1]))
            if len(set(yte)) == 2:
                aucs.append(roc_auc_score(yte, pr))
        results[name] = {"brier": float(np.mean(briers)), "log_loss": float(np.mean(losses)), "auc": float(np.mean(aucs)) if aucs else None}

    base = results["baseline_rate"]["brier"]
    best = min((k for k in results if k != "baseline_rate"), key=lambda k: results[k]["brier"])
    chosen = best if results[best]["brier"] <= base * (1 - CLS_MIN_GAIN) else "baseline_rate"
    importances = _importances(_cls_candidates(n)[chosen], p, y, fs[-1], names, scoring="neg_brier_score") if chosen != "baseline_rate" else []
    model = _cls_candidates(n)[chosen]().fit(p.X, y)
    return {
        "algorithm": chosen,
        "payload": {"kind": "classification", "model": model, "names": names, "medians": p.medians.tolist(), "base_rate": pos / n},
        "metrics": {
            "metric": "brier",
            "unit": "probability",
            "baseline": base,
            "model": results[chosen]["brier"],
            "candidates": {k: v["brier"] for k, v in results.items()},
            "auc": results[chosen]["auc"],
            "log_loss": results[chosen]["log_loss"],
            "skill": 1 - results[chosen]["brier"] / base if base > 0 else 0.0,
            "base_rate": pos / n,
            "folds": len(fs),
            "test_rows": int(sum(e - s for s, e in fs)),
        },
        "importances": importances,
    }


def _importances(make, p: Prepared, y: np.ndarray, fold: tuple[int, int], names: list[str], scoring: str) -> list[dict]:
    train_end, test_end = fold
    if test_end - train_end < 5 or len(set(np.round(y[:train_end], 6))) < 2:
        return []
    m = make().fit(p.X[:train_end], y[:train_end])
    r = permutation_importance(m, p.X[train_end:test_end], y[train_end:test_end], n_repeats=8, random_state=0, scoring=scoring)
    out = [{"feature": names[i], "importance": float(r.importances_mean[i]), "std": float(r.importances_std[i])} for i in range(len(names))]
    return sorted(out, key=lambda d: -d["importance"])


# ----------------------------------------------------------------------------------------------- prediction


def predict(payload: dict, rows: list[list[float | None]]) -> list[dict]:
    names = payload["names"]
    if any(len(r) != len(names) for r in rows):
        raise InvalidInput(f"every row must have {len(names)} values")
    med = np.array(payload["medians"], dtype=float)
    X = np.array([[np.nan if v is None else float(v) for v in r] for r in rows], dtype=float).reshape(len(rows), len(names))
    bad = ~np.isfinite(X)
    X[bad] = np.take(med, np.where(bad)[1])
    m = payload["model"]
    if payload["kind"] == "regression":
        pred = m.predict(X)
        lo, hi = payload["q"]
        return [{"value": float(np.expm1(v)), "lower": float(max(0.0, np.expm1(v + lo))), "upper": float(np.expm1(v + hi))} for v in pred]
    pr = _proba(m, X)
    return [{"probability": float(v)} for v in pr]


# ----------------------------------------------------------------------------------------------- time series


def forecast(series: list[float], horizon: int) -> dict:
    y = np.array(series, dtype=float)
    if len(y) < MIN_SERIES:
        raise InsufficientData(f"{len(y)} weeks of history; at least {MIN_SERIES} are needed")
    if np.any(~np.isfinite(y)) or np.any(y < 0):
        raise InvalidInput("counts must be finite and non-negative")
    if not 1 <= horizon <= 12:
        raise InvalidInput("horizon must be 1 to 12 weeks")

    def mean4(h):
        return float(np.mean(h[-4:]))

    def naive(h):
        return float(h[-1])

    def trend(h):
        w = h[-12:]
        x = np.arange(len(w)).reshape(-1, 1)
        m = Ridge(alpha=1.0).fit(x, w)
        return lambda step: float(max(0.0, m.predict([[len(w) - 1 + step]])[0]))

    candidates = {"baseline_mean_4_weeks": lambda h: (lambda step: mean4(h)), "last_week": lambda h: (lambda step: naive(h)), "linear_trend": trend}
    tests = range(max(4, len(y) - 8), len(y))
    scores, residuals = {}, {}
    for name, fit in candidates.items():
        errs = [y[i] - fit(y[:i])(1) for i in tests]
        scores[name] = float(np.mean(np.abs(errs)))
        residuals[name] = np.array(errs)
    base = scores["baseline_mean_4_weeks"]
    best = min((k for k in scores if k != "baseline_mean_4_weeks"), key=lambda k: scores[k])
    chosen = best if scores[best] <= base * (1 - REG_MIN_GAIN) else "baseline_mean_4_weeks"
    q_lo, q_hi = np.quantile(residuals[chosen], 0.1), np.quantile(residuals[chosen], 0.9)
    f = candidates[chosen](y)
    points = []
    for step in range(1, horizon + 1):
        v = f(step)
        widen = math.sqrt(step)
        points.append({"step": step, "value": v, "lower": float(max(0.0, v + q_lo * widen)), "upper": float(max(0.0, v + q_hi * widen))})

    med = float(np.median(y))
    mad = float(np.median(np.abs(y - med)))
    anomalies = []
    if mad > 0:
        for i, v in enumerate(y):
            z = 0.6745 * (v - med) / mad
            if abs(z) > 3.5:
                anomalies.append({"index": i, "value": float(v), "score": float(z)})
    return {
        "algorithm": chosen,
        "points": points,
        "metrics": {"metric": "mae", "unit": "items per week", "baseline": base, "model": scores[chosen], "candidates": scores,
                    "skill": 1 - scores[chosen] / base if base > 0 else 0.0, "backtest_weeks": len(list(tests)), "interval": "80%"},
        "anomalies": anomalies,
    }


# ----------------------------------------------------------------------------------------------- model blobs


def dump(payload: dict, key: bytes) -> tuple[str, str]:
    buf = io.BytesIO()
    joblib.dump(payload, buf, compress=3)
    raw = buf.getvalue()
    return base64.b64encode(raw).decode(), hmac.new(key, raw, hashlib.sha256).hexdigest()


def load(blob: str, signature: str, key: bytes) -> dict:
    try:
        raw = base64.b64decode(blob, validate=True)
    except Exception as ex:  # noqa: BLE001
        raise InvalidInput("model is not valid base64") from ex
    expected = hmac.new(key, raw, hashlib.sha256).hexdigest()
    # Only models this service produced (signed with the shared key) are ever deserialized.
    if not hmac.compare_digest(expected, signature or ""):
        raise InvalidInput("model signature does not match")
    return joblib.load(io.BytesIO(raw))
