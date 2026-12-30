//! A bounded HTTPS listener on one explicitly selected phone interface.
//! Only the display grants in this replica DB are valid here.
use super::{AndroidScheduleEngine, FfiError};
use axum::{
    extract::{DefaultBodyLimit, Query, State},
    http::{HeaderMap, StatusCode},
    response::Response,
    routing::{get, post},
    Json, Router,
};
use axum_server::{tls_rustls::RustlsConfig, Handle};
use chrono::{DateTime, Utc};
use rusqlite::Connection;
use std::{
    net::{Ipv4Addr, SocketAddr, TcpListener},
    sync::{
        atomic::{AtomicBool, Ordering},
        Arc, Mutex,
    },
    time::{Duration, Instant},
};
use sync_engine::{
    display, get_meta, set_meta, sha256_hex, DeviceRole, PairRequest, PairResponse, PairingStore,
    ReplicaSyncEngine,
};

const WINDOW: u32 = 300;
const IDENTITY: &str = "display_tls_v1";
const PORT: &str = "display_port";

#[derive(uniffi::Record)]
pub struct FfiDisplayDevice {
    pub id: String,
    pub name: String,
    pub last_seen: Option<String>,
}

#[derive(uniffi::Record)]
pub struct FfiDisplayShare {
    pub endpoint: Option<String>,
    pub fingerprint: Option<String>,
    pub code: Option<String>,
    pub remaining_secs: u32,
    pub devices: Vec<FfiDisplayDevice>,
}

fn failure(_: impl std::fmt::Display) -> FfiError {
    FfiError::Network {
        msg: "display_service".into(),
    }
}

// Private app storage, excluded from backup and from all replica payloads.
// Reopen with the same pin, including after an IP address change.
#[derive(serde::Serialize, serde::Deserialize)]
struct Identity {
    cert: Vec<u8>,
    key: Vec<u8>,
}

fn tls(conn: &Connection, ip: Ipv4Addr) -> Result<(RustlsConfig, String), FfiError> {
    let identity: Identity = if let Some(raw) = get_meta(conn, IDENTITY)? {
        serde_json::from_str(&raw).map_err(failure)?
    } else {
        let params = rcgen::CertificateParams::new(vec![ip.to_string()]).map_err(failure)?;
        let key = rcgen::KeyPair::generate().map_err(failure)?;
        let cert = params.self_signed(&key).map_err(failure)?;
        let identity = Identity {
            cert: cert.der().to_vec(),
            key: key.serialize_der(),
        };
        set_meta(
            conn,
            IDENTITY,
            &serde_json::to_string(&identity).map_err(failure)?,
        )?;
        identity
    };
    let pin = sha256_hex(&identity.cert);
    let key = rustls::pki_types::PrivatePkcs8KeyDer::from(identity.key);
    #[allow(deprecated)]
    let provider = Arc::new(rustls::crypto::ring::default_provider());
    let config = rustls::ServerConfig::builder_with_provider(provider)
        .with_safe_default_protocol_versions()
        .map_err(failure)?
        .with_no_client_auth()
        .with_single_cert(vec![identity.cert.into()], key.into())
        .map_err(failure)?;
    Ok((RustlsConfig::from_config(Arc::new(config)), pin))
}

fn grants(phone: &ReplicaSyncEngine) -> PairingStore<'_> {
    PairingStore::new(phone.repo().connection(), &phone.device_id)
}

pub(super) struct Session {
    phone: Arc<Mutex<ReplicaSyncEngine>>,
    handle: Handle<SocketAddr>,
    endpoint: String,
    pin: String,
    code: String,
    until: Instant,
    expires: DateTime<Utc>,
    active: AtomicBool,
    redeemed: AtomicBool,
}

impl Session {
    fn remaining(&self) -> Duration {
        if !self.active.load(Ordering::Acquire) {
            return Duration::ZERO;
        }
        self.until
            .saturating_duration_since(Instant::now())
            .min((self.expires - Utc::now()).to_std().unwrap_or_default())
    }
    fn stop(&self) {
        self.active.store(false, Ordering::Release);
        self.handle.shutdown();
    }
    fn phone(&self) -> Result<std::sync::MutexGuard<'_, ReplicaSyncEngine>, StatusCode> {
        let guard = self
            .phone
            .lock()
            .map_err(|_| StatusCode::INTERNAL_SERVER_ERROR)?;
        if self.remaining().is_zero() {
            // An expired sharing window does not revoke a display grant.
            return Err(StatusCode::SERVICE_UNAVAILABLE);
        }
        Ok(guard)
    }
}

async fn pair(
    State(s): State<Arc<Session>>,
    Json(req): Json<PairRequest>,
) -> Result<Json<PairResponse>, StatusCode> {
    let phone = s.phone()?;
    let grant = grants(&phone)
        .redeem(&req, &s.pin, Utc::now())
        .map_err(display::status)?;
    s.redeemed.store(true, Ordering::Release);
    Ok(Json(grant))
}

async fn ping(
    State(s): State<Arc<Session>>,
    headers: HeaderMap,
) -> Result<Json<serde_json::Value>, (StatusCode, &'static str)> {
    let token = display::bearer(&headers).map_err(|e| (e, "missing bearer token"))?;
    let phone = s.phone().map_err(|e| (e, "unavailable"))?;
    let device = grants(&phone)
        .authenticate(token, Utc::now())
        .map_err(|e| (display::status(e), "unauthorized"))?;
    Ok(Json(
        serde_json::json!({"status":"ok","device_id":device.device_id,"server_device_id":phone.device_id,"role":device.role}),
    ))
}

async fn agenda(
    State(s): State<Arc<Session>>,
    headers: HeaderMap,
    Query(query): Query<display::AgendaQuery>,
) -> Result<Response, StatusCode> {
    display::respond(headers, query, move |token| {
        let phone = s.phone()?;
        let grant = grants(&phone)
            .authenticate(token, Utc::now())
            .map_err(display::status)?;
        if grant.role != DeviceRole::Display {
            return Err(StatusCode::FORBIDDEN);
        }
        Ok((
            display::Source::android(&phone).map_err(display::status)?,
            phone
                .repo()
                .load_snapshot()
                .map_err(|_| StatusCode::INTERNAL_SERVER_ERROR)?,
        ))
    })
    .await
}

#[uniffi::export]
impl AndroidScheduleEngine {
    pub fn start_display_share(&self, address: String) -> Result<(), FfiError> {
        self.start_share(&address, WINDOW)
    }

    pub fn stop_display_share(&self) -> Result<(), FfiError> {
        if let Some(session) = self.sharing.lock().map_err(failure)?.take() {
            session.stop()
        }
        Ok(())
    }

    pub fn display_share_status(&self) -> Result<FfiDisplayShare, FfiError> {
        let mut state = self.sharing.lock().map_err(failure)?;
        let phone = self.lock_engine()?;
        let devices = grants(&phone)
            .list()?
            .into_iter()
            .filter(|d| d.revoked_at.is_none() && d.role == DeviceRole::Display)
            .map(|d| FfiDisplayDevice {
                id: d.device_id,
                name: d.device_name,
                last_seen: d.last_seen_at.map(|t| t.to_rfc3339()),
            })
            .collect();
        let mut share = FfiDisplayShare {
            endpoint: None,
            fingerprint: None,
            code: None,
            remaining_secs: 0,
            devices,
        };
        if let Some(session) = state.as_ref() {
            let left = session.remaining();
            if left.is_zero() {
                session.stop();
                *state = None;
            } else {
                share.endpoint = Some(session.endpoint.clone());
                share.fingerprint = Some(session.pin.clone());
                if !session.redeemed.load(Ordering::Acquire) {
                    share.code = Some(session.code.clone());
                }
                share.remaining_secs = left.as_secs_f64().ceil() as u32;
            }
        }
        Ok(share)
    }

    pub fn revoke_display(&self, id: String) -> Result<(), FfiError> {
        let phone = self.lock_engine()?;
        grants(&phone).revoke(&id, Utc::now())?;
        Ok(())
    }
}

impl AndroidScheduleEngine {
    fn start_share(&self, address: &str, seconds: u32) -> Result<(), FfiError> {
        let ip: Ipv4Addr = address.parse().map_err(failure)?;
        if !(ip.is_private()
            || ip.is_link_local()
            || ip.is_loopback()
            || ip.octets()[0] == 100 && (64..=127).contains(&ip.octets()[1]))
        {
            return Err(failure("address"));
        }
        let mut state = self.sharing.lock().map_err(failure)?;
        if let Some(old) = state.as_ref() {
            if !old.remaining().is_zero() {
                return Ok(());
            }
            old.stop();
        }
        let phone = self.lock_engine()?;
        let conn = phone.repo().connection();
        let (config, pin) = tls(conn, ip)?;
        let port = get_meta(conn, PORT)?
            .and_then(|v| v.parse::<u16>().ok())
            .unwrap_or(0);
        let listener = TcpListener::bind((ip, port))
            .or_else(|_| TcpListener::bind((ip, 0)))
            .map_err(failure)?;
        listener.set_nonblocking(true).map_err(failure)?;
        let addr = listener.local_addr().map_err(failure)?;
        let endpoint = addr.to_string();
        set_meta(conn, PORT, &addr.port().to_string())?;
        let _rt = self.rt.enter();
        let server = axum_server::from_tcp_rustls(listener, config).map_err(failure)?;
        let ticket = grants(&phone).issue(
            DeviceRole::Display,
            seconds.into(),
            vec![endpoint.clone()],
            &pin,
            Utc::now(),
        )?;
        let session = Arc::new(Session {
            phone: self.engine.clone(),
            handle: Handle::new(),
            endpoint,
            pin,
            code: ticket.pairing_code_6digit,
            expires: ticket.expires_at,
            until: Instant::now() + Duration::from_secs(seconds.into()),
            active: AtomicBool::new(true),
            redeemed: AtomicBool::new(false),
        });
        let router = Router::new()
            .route("/lan/v1/pair", post(pair))
            .route("/lan/v1/ping", get(ping))
            .route(display::PATH, get(agenda))
            .layer(DefaultBodyLimit::max(4096))
            .with_state(session.clone());
        *state = Some(session.clone());
        self.rt.spawn(async move {
            let serving = server
                .handle(session.handle.clone())
                .serve(router.into_make_service());
            tokio::select! {
                _=serving=>{},
                _=tokio::time::sleep(session.remaining())=>{},
            }
            session.stop();
        });
        Ok(())
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn expires_without_ui_polling() {
        let phone = AndroidScheduleEngine::open_in_memory("test-phone".into()).unwrap();
        phone.start_share("127.0.0.1", 1).unwrap();
        let state = phone.display_share_status().unwrap();
        let endpoint = state.endpoint.unwrap();
        let pin = state.fingerprint;
        phone
            .rt
            .block_on(sync_engine::LanSyncHttpClient::probe(
                &endpoint,
                pin.clone(),
            ))
            .unwrap();
        std::thread::sleep(Duration::from_millis(1200));
        assert!(phone
            .rt
            .block_on(sync_engine::LanSyncHttpClient::probe(&endpoint, pin))
            .is_err());
        assert_eq!(phone.display_share_status().unwrap().remaining_secs, 0);
    }
}
