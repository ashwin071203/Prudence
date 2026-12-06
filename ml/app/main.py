"""PRUDENCE ML service: training, prediction and forecasting for the .NET API. Internal only; not exposed publicly."""
from __future__ import annotations

import hmac
import os
import platform
import time

import numpy as np
import sklearn
from fastapi import Depends, FastAPI, Header, HTTPException, Request
from fastapi.responses import JSONResponse
from pydantic import BaseModel, Field

from . import modeling

VERSION = "1.0.0"
MAX_ROWS = 50_000
MAX_FEATURES = 64


def _key() -> bytes:
    key = os.environ.get("ML_SERVICE_KEY", "")
    if len(key) < 16:
        raise RuntimeError("ML_SERVICE_KEY must be set to at least 16 characters")
    return key.encode()


KEY = _key()
app = FastAPI(title="PRUDENCE ML service", version=VERSION, docs_url=None, redoc_url=None, openapi_url=None)


def authorize(authorization: str = Header(default="")) -> None:
    if not hmac.compare_digest(authorization, f"Bearer {KEY.decode()}"):
        raise HTTPException(status_code=401, detail="unauthorized")


@app.exception_handler(modeling.InsufficientData)
async def _insufficient(_: Request, ex: modeling.InsufficientData):
    return JSONResponse(status_code=422, content={"error": "insufficient_data", "detail": str(ex)})


@app.exception_handler(modeling.InvalidInput)
async def _invalid(_: Request, ex: modeling.InvalidInput):
    return JSONResponse(status_code=400, content={"error": "invalid_input", "detail": str(ex)})


class TrainRequest(BaseModel):
    task: str = Field(pattern="^(regression|classification)$")
    feature_names: list[str] = Field(min_length=1, max_length=MAX_FEATURES)
    features: list[list[float | None]] = Field(max_length=MAX_ROWS)
    labels: list[float] = Field(max_length=MAX_ROWS)
    timestamps: list[float] = Field(max_length=MAX_ROWS)


class PredictRequest(BaseModel):
    model: str
    signature: str
    rows: list[list[float | None]] = Field(max_length=MAX_ROWS)


class ForecastRequest(BaseModel):
    series: list[float] = Field(max_length=520)
    horizon: int = 4


@app.get("/health")
def health() -> dict:
    return {"status": "ok", "version": VERSION, "python": platform.python_version(), "scikit_learn": sklearn.__version__, "numpy": np.__version__}


@app.post("/v1/train", dependencies=[Depends(authorize)])
def train(req: TrainRequest) -> dict:
    started = time.perf_counter()
    p = modeling.prepare(req.features, req.labels, req.timestamps, len(req.feature_names))
    result = modeling.train_regression(p, req.feature_names) if req.task == "regression" else modeling.train_classification(p, req.feature_names)
    blob, signature = modeling.dump(result["payload"], KEY)
    return {
        "algorithm": result["algorithm"],
        "metrics": result["metrics"],
        "importances": result["importances"],
        "medians": dict(zip(req.feature_names, p.medians.tolist())),
        "rows": int(len(p.y)),
        "imputed_values": p.imputed,
        "dropped_rows": p.dropped,
        "model": blob,
        "signature": signature,
        "versions": {"scikit_learn": sklearn.__version__, "service": VERSION},
        "duration_ms": int((time.perf_counter() - started) * 1000),
    }


@app.post("/v1/predict", dependencies=[Depends(authorize)])
def predict(req: PredictRequest) -> dict:
    payload = modeling.load(req.model, req.signature, KEY)
    return {"predictions": modeling.predict(payload, req.rows)}


@app.post("/v1/forecast", dependencies=[Depends(authorize)])
def forecast(req: ForecastRequest) -> dict:
    return modeling.forecast(req.series, req.horizon)
