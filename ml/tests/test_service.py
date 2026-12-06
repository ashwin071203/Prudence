import os

os.environ.setdefault("ML_SERVICE_KEY", "test-key-0123456789abcdef")

import numpy as np  # noqa: E402
import pytest  # noqa: E402
from fastapi.testclient import TestClient  # noqa: E402

from app import modeling  # noqa: E402
from app.main import app  # noqa: E402

AUTH = {"Authorization": "Bearer test-key-0123456789abcdef"}
client = TestClient(app)


def durations(n=120, seed=1, signal=True):
    """Synthetic work items: priority and size drive duration when `signal` is on; otherwise pure noise."""
    rng = np.random.default_rng(seed)
    priority = rng.integers(0, 4, n)
    size = rng.integers(1, 9, n)
    noise = rng.lognormal(0, 0.25, n)
    y = (2 + 3 * size + 4 * (3 - priority)) * noise if signal else rng.lognormal(2, 0.6, n)
    X = np.column_stack([priority, size, rng.normal(0, 1, n)])
    t = np.arange(n, dtype=float)
    return X.tolist(), y.tolist(), t.tolist()


def train(task, X, y, t, names=("priority", "size", "noise")):
    return client.post("/v1/train", headers=AUTH, json={"task": task, "feature_names": list(names), "features": X, "labels": y, "timestamps": t})


def test_health_reports_versions_without_auth():
    r = client.get("/health")
    assert r.status_code == 200 and r.json()["scikit_learn"]


def test_requests_without_the_shared_key_are_rejected():
    X, y, t = durations()
    assert client.post("/v1/train", json={"task": "regression", "feature_names": ["a", "b", "c"], "features": X, "labels": y, "timestamps": t}).status_code == 401
    assert client.post("/v1/forecast", headers={"Authorization": "Bearer wrong"}, json={"series": [1] * 10}).status_code == 401


def test_regression_beats_baseline_when_there_is_signal_and_intervals_are_measured():
    X, y, t = durations()
    r = train("regression", X, y, t)
    assert r.status_code == 200, r.text
    body = r.json()
    m = body["metrics"]
    assert body["algorithm"] != "baseline_median"
    assert m["model"] < m["baseline"] and m["skill"] > 0.05
    assert 0 <= m["interval_coverage_last_fold"] <= 1
    assert body["importances"][0]["feature"] in ("size", "priority")
    # Predictions: larger items take longer; intervals contain the point estimate.
    p = client.post("/v1/predict", headers=AUTH, json={"model": body["model"], "signature": body["signature"], "rows": [[3, 1, 0], [0, 8, 0], [None, 4, 0]]}).json()["predictions"]
    assert p[1]["value"] > p[0]["value"]
    assert all(q["lower"] <= q["value"] <= q["upper"] for q in p)


def test_regression_keeps_the_baseline_when_features_carry_no_signal():
    X, y, t = durations(signal=False, seed=7)
    body = train("regression", X, y, t).json()
    assert body["algorithm"] == "baseline_median"
    assert body["importances"] == []


def test_validation_is_temporal_not_shuffled():
    # The relationship flips half-way through: a shuffled split would hide it, a temporal split exposes it.
    assert modeling.folds(100) == [(60, 73), (73, 87), (87, 100)]


def test_insufficient_data_is_reported_not_guessed():
    X, y, t = durations(n=12)
    r = train("regression", X, y, t)
    assert r.status_code == 422 and "at least 30" in r.json()["detail"]
    rng = np.random.default_rng(3)
    X = rng.normal(size=(60, 3)).tolist()
    labels = [1.0] * 2 + [0.0] * 58
    r = train("classification", X, labels, list(range(60)))
    assert r.status_code == 422 and "positive" in r.json()["detail"]


def test_classification_reports_brier_against_base_rate():
    rng = np.random.default_rng(5)
    n = 200
    slack = rng.normal(0, 1, n)
    risk = 1 / (1 + np.exp(-(-2.5 * slack)))
    y = (rng.random(n) < risk).astype(float)
    X = np.column_stack([slack, rng.normal(0, 1, n)]).tolist()
    body = train("classification", X, y.tolist(), list(range(n)), names=("slack", "noise")).json()
    m = body["metrics"]
    assert body["algorithm"] != "baseline_rate"
    assert m["model"] < m["baseline"]
    assert m["auc"] > 0.7
    p = client.post("/v1/predict", headers=AUTH, json={"model": body["model"], "signature": body["signature"], "rows": [[-2, 0], [2, 0]]}).json()["predictions"]
    assert p[0]["probability"] > p[1]["probability"]


def test_tampered_models_are_never_deserialized():
    X, y, t = durations()
    body = train("regression", X, y, t).json()
    r = client.post("/v1/predict", headers=AUTH, json={"model": body["model"], "signature": "0" * 64, "rows": [[1, 1, 1]]})
    assert r.status_code == 400 and "signature" in r.json()["detail"]


def test_wrong_row_width_is_rejected():
    X, y, t = durations()
    body = train("regression", X, y, t).json()
    r = client.post("/v1/predict", headers=AUTH, json={"model": body["model"], "signature": body["signature"], "rows": [[1, 1]]})
    assert r.status_code == 400


def test_forecast_backtests_against_a_baseline_and_flags_anomalies():
    series = [10, 11, 9, 10, 12, 10, 11, 60, 10, 11, 12, 10]
    body = client.post("/v1/forecast", headers=AUTH, json={"series": series, "horizon": 3}).json()
    assert len(body["points"]) == 3
    assert all(p["lower"] <= p["value"] <= p["upper"] for p in body["points"])
    assert body["metrics"]["backtest_weeks"] == 8
    assert any(a["index"] == 7 for a in body["anomalies"])
    trend = [float(i * 2) for i in range(16)]
    assert client.post("/v1/forecast", headers=AUTH, json={"series": trend, "horizon": 2}).json()["algorithm"] == "linear_trend"
    assert client.post("/v1/forecast", headers=AUTH, json={"series": [1, 2, 3], "horizon": 2}).status_code == 422


@pytest.mark.parametrize("bad", [[-1.0] * 10, [1.0] * 10 + [-0.5]])
def test_forecast_rejects_invalid_counts(bad):
    assert client.post("/v1/forecast", headers=AUTH, json={"series": bad, "horizon": 2}).status_code in (400, 422)


def test_forecast_rejects_out_of_range_horizon():
    assert client.post("/v1/forecast", headers=AUTH, json={"series": [1.0] * 10, "horizon": 13}).status_code == 400
