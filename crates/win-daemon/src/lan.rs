use axum::extract::{Query, State};
use axum::http::{HeaderMap, StatusCode};
use axum::routing::{get, post};
use axum::{Json, Router};
use chrono::Utc;
use serde_json::json;
use sync_engine::display;
use sync_engine::{
    OpApplyStatus, PairRequest, PairResponse, SyncBatchRequest, SyncBatchResponse, SyncError,
};

use crate::events::DaemonWsEvent;
use crate::modules;
use crate::loopback::DaemonAppState;

pub fn build_lan_router(state: DaemonAppState) -> Router {
    Router::new()
        .route("/lan/v1/pair", post(pair_handler))
        .route("/lan/v1/ping", get(ping_handler))
        .route("/lan/v1/sync", post(sync_handler))
        .route(
            display::PATH,
            get(agenda_handler).route_layer(axum::middleware::from_fn_with_state(
                state.modules.clone(),
                modules::tablink,
            )),
        )
        .with_state(state)
}

fn extract_bearer_token(headers: &HeaderMap) -> Result<&str, (StatusCode, String)> {
    display::bearer(headers).map_err(|status| (status, "missing bearer token".into()))
}

fn map_lan_err(err: SyncError) -> (StatusCode, String) {
    let code = match err {
        SyncError::Unauthorized => StatusCode::UNAUTHORIZED,
        SyncError::RateLimited => StatusCode::TOO_MANY_REQUESTS,
        SyncError::NotFound(_) => StatusCode::NOT_FOUND,
        SyncError::InvalidEndpoint(_) => StatusCode::CONFLICT,
        _ => StatusCode::INTERNAL_SERVER_ERROR,
    };
    (
        code,
        code.canonical_reason().unwrap_or("request failed").into(),
    )
}

async fn pair_handler(
    State(state): State<DaemonAppState>,
    Json(mut req): Json<PairRequest>,
) -> Result<Json<PairResponse>, (StatusCode, String)> {
    if !state.modules.enabled(modules::DISPLAY).await {
        if req.expected_role == Some(sync_engine::DeviceRole::Display) {
            return Err(modules::disabled());
        }
        // Even an untyped request may only redeem a phone ticket while sharing is off.
        // PairingStore checks this inside the transaction, before consuming the ticket.
        req.expected_role = Some(sync_engine::DeviceRole::Sync);
    }
    let now = Utc::now();
    let resp = state
        .authority
        .lock()
        .map_err(|_| (StatusCode::INTERNAL_SERVER_ERROR, "mutex poisoned".into()))?
        .pairing()
        .redeem(&req, &state.cert_fingerprint_sha256, now)
        .map_err(map_lan_err)?;

    let _ = state.events_tx.send(DaemonWsEvent::DevicePaired {
        device_id: req.device_id,
        device_name: req.device_name,
        timestamp: now,
    });
    Ok(Json(resp))
}

async fn ping_handler(
    State(state): State<DaemonAppState>,
    headers: HeaderMap,
) -> Result<Json<serde_json::Value>, (StatusCode, String)> {
    let token = extract_bearer_token(&headers)?;
    let display_enabled = state.modules.enabled(modules::DISPLAY).await;
    let pc = state
        .authority
        .lock()
        .map_err(|_| (StatusCode::INTERNAL_SERVER_ERROR, "mutex poisoned".into()))?;
    let device = pc
        .pairing()
        .authenticate(token, Utc::now())
        .map_err(map_lan_err)?;
    if device.role == sync_engine::DeviceRole::Display && !display_enabled {
        return Err(modules::disabled());
    }
    Ok(Json(json!({
        "status": "ok",
        "device_id": device.device_id,
        "role": device.role,
        "server_device_id": pc.server_device_id,
    })))
}

async fn agenda_handler(
    State(state): State<DaemonAppState>,
    headers: HeaderMap,
    Query(query): Query<display::AgendaQuery>,
) -> Result<axum::response::Response, StatusCode> {
    display::respond(headers, query, move |token| {
        let pc = state
            .authority
            .lock()
            .map_err(|_| StatusCode::INTERNAL_SERVER_ERROR)?;
        let device = pc
            .pairing()
            .authenticate(token, Utc::now())
            .map_err(display::status)?;
        if device.role != sync_engine::DeviceRole::Display {
            return Err(StatusCode::FORBIDDEN);
        }
        Ok((
            display::Source::windows(&pc).map_err(display::status)?,
            pc.repo()
                .load_snapshot()
                .map_err(|_| StatusCode::INTERNAL_SERVER_ERROR)?,
        ))
    })
    .await
}

async fn sync_handler(
    State(state): State<DaemonAppState>,
    headers: HeaderMap,
    Json(req): Json<SyncBatchRequest>,
) -> Result<Json<SyncBatchResponse>, (StatusCode, String)> {
    let token = extract_bearer_token(&headers)?;
    let now = Utc::now();
    let (resp, new_conflicts) = {
        let guard = state
            .authority
            .lock()
            .map_err(|_| (StatusCode::INTERNAL_SERVER_ERROR, "mutex poisoned".into()))?;
        let device = guard
            .pairing()
            .authenticate(token, now)
            .map_err(map_lan_err)?;
        if device.role != sync_engine::DeviceRole::Sync
            || device.device_id != req.device_id
            || req.ops.iter().any(|op| op.device_id != device.device_id)
        {
            return Err((
                StatusCode::FORBIDDEN,
                "sync permission or device mismatch".into(),
            ));
        }
        let resp = guard.process_sync_batch(&req, now).map_err(map_lan_err)?;
        let queued_ids: Vec<uuid::Uuid> = resp
            .op_statuses
            .iter()
            .filter_map(|status| match status {
                OpApplyStatus::ConflictQueued { conflict_id, .. } => Some(*conflict_id),
                _ => None,
            })
            .collect();
        let mut conflicts_info = Vec::with_capacity(queued_ids.len());
        if !queued_ids.is_empty() {
            if let Ok(pending) = guard.list_conflicts(true) {
                let by_id: std::collections::HashMap<_, _> =
                    pending.into_iter().map(|c| (c.conflict_id, c)).collect();
                for conflict_id in queued_ids {
                    if let Some(c) = by_id.get(&conflict_id) {
                        conflicts_info.push((
                            c.conflict_id,
                            c.entity_type.as_str().to_string(),
                            c.entity_id,
                            c.device_id.clone(),
                        ));
                    }
                }
            }
        }
        (resp, conflicts_info)
    };

    let mut applied_ops = 0usize;
    let mut auto_merged_ops = 0usize;
    let mut queued_conflicts = 0usize;
    for status in &resp.op_statuses {
        match status {
            OpApplyStatus::Applied { .. } => applied_ops += 1,
            OpApplyStatus::AutoMerged { .. } => auto_merged_ops += 1,
            OpApplyStatus::ConflictQueued { .. } => queued_conflicts += 1,
        }
    }

    for (conflict_id, entity_type, entity_id, device_id) in new_conflicts {
        let _ = state.events_tx.send(DaemonWsEvent::ConflictDetected {
            conflict_id,
            entity_type,
            entity_id,
            device_id,
            timestamp: now,
        });
    }

    let _ = state.events_tx.send(DaemonWsEvent::SyncCompleted {
        device_id: req.device_id,
        applied_ops,
        auto_merged_ops,
        queued_conflicts,
        new_cursor: resp.new_cursor,
        timestamp: now,
    });

    Ok(Json(resp))
}
