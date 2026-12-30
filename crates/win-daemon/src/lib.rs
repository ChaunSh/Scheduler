pub mod events;
pub mod lan;
pub mod loopback;
pub mod modules;
pub mod tls;

use std::net::SocketAddr;
use std::sync::{Arc, Mutex};

use schedule_core::ScheduleRepository;
use sync_engine::{AuthoritySyncEngine, LanMdnsAdvertiser};
use tokio::sync::broadcast;
use tokio::task::JoinHandle;
use uuid::Uuid;
use win_ai_mail::{AiMailService, WindowsCredentialStore};

pub use events::DaemonWsEvent;
pub use lan::build_lan_router;
pub use loopback::{
    build_canvas_http_client, build_loopback_router, DaemonAppState, HealthResponse,
    SyncStatusResponse,
};
pub use tls::generate_lan_tls_config;

/// Generates a cryptographically random 32-byte (64 hex chars) Bearer token using OS entropy.
pub fn generate_bearer_token() -> String {
    format!("{}{}", Uuid::new_v4().simple(), Uuid::new_v4().simple())
}

pub struct DaemonHandle {
    pub loopback_addr: SocketAddr,
    pub lan_addr: SocketAddr,
    pub auth_token: String,
    pub cert_fingerprint_sha256: String,
    pub server_device_id: String,
    pub state: DaemonAppState,
    loopback_task: JoinHandle<()>,
    lan_server_handle: axum_server::Handle<SocketAddr>,
    lan_task: JoinHandle<()>,
    mdns: Option<LanMdnsAdvertiser>,
}

impl DaemonHandle {
    pub async fn shutdown(self) {
        if let Some(mdns) = self.mdns {
            mdns.stop();
        }
        self.loopback_task.abort();
        self.lan_server_handle.shutdown();
        let _ = self.lan_task.await;
    }
}

pub async fn spawn_daemon_servers(
    repo: ScheduleRepository,
    loopback_bind: SocketAddr,
    lan_bind: SocketAddr,
    enable_mdns: bool,
) -> anyhow::Result<DaemonHandle> {
    let cache_dir = std::env::temp_dir().join(format!("scheduler-cache-{}", Uuid::now_v7().simple()));
    let ai_mail = AiMailService::open_in_memory(cache_dir, Arc::new(WindowsCredentialStore))?;
    spawn_daemon_servers_with_services(repo, ai_mail, loopback_bind, lan_bind, enable_mdns).await
}

pub async fn spawn_daemon_servers_with_services(
    repo: ScheduleRepository,
    ai_mail: AiMailService,
    loopback_bind: SocketAddr,
    lan_bind: SocketAddr,
    enable_mdns: bool,
) -> anyhow::Result<DaemonHandle> {
    spawn_with_modules(repo, ai_mail, loopback_bind, lan_bind, enable_mdns, modules::ModulePolicy::default()).await
}

pub async fn spawn_with_modules(
    repo: ScheduleRepository,
    ai_mail: AiMailService,
    loopback_bind: SocketAddr,
    lan_bind: SocketAddr,
    enable_mdns: bool,
    modules: modules::ModulePolicy,
) -> anyhow::Result<DaemonHandle> {
    let authority_engine = AuthoritySyncEngine::new(repo)?;
    let server_device_id = authority_engine.server_device_id.clone();
    let conn = authority_engine.repo().connection();
    #[cfg(windows)]
    let tls = tls::authority_tls(authority_engine.repo())?;
    #[cfg(not(windows))]
    let tls = generate_lan_tls_config()?;
    let loopback_listener = tokio::net::TcpListener::bind(loopback_bind).await?;
    let loopback_addr = loopback_listener.local_addr()?;

    // A manual pairing should survive restarting Windows even on networks
    // that block mDNS. Fall back to a dynamic port if the saved one is busy.
    let saved_port = sync_engine::get_meta(conn, "lan_listener_port")?
        .and_then(|s| s.parse::<u16>().ok())
        .filter(|p| *p > 0 && lan_bind.port() == 0);
    let std_lan_listener = if let Some(port) = saved_port {
        std::net::TcpListener::bind((lan_bind.ip(), port))
            .or_else(|_| std::net::TcpListener::bind(lan_bind))?
    } else {
        std::net::TcpListener::bind(lan_bind)?
    };
    std_lan_listener.set_nonblocking(true)?;
    let lan_addr = std_lan_listener.local_addr()?;
    sync_engine::set_meta(conn, "lan_listener_port", &lan_addr.port().to_string())?;
    let authority = Arc::new(Mutex::new(authority_engine));

    let auth_token = generate_bearer_token();
    let (events_tx, _) = broadcast::channel(128);

    let state = DaemonAppState {
        modules,
        auth_token: auth_token.clone(),
        version: env!("CARGO_PKG_VERSION").to_string(),
        lan_port: lan_addr.port(),
        cert_fingerprint_sha256: tls.cert_fingerprint_sha256.clone(),
        authority,
        ai_mail: Arc::new(ai_mail),
        events_tx,
        http_client: build_canvas_http_client()?,
    };

    let loopback_router = build_loopback_router(state.clone());
    let loopback_task = tokio::spawn(async move {
        let _ = axum::serve(loopback_listener, loopback_router).await;
    });

    let lan_router = build_lan_router(state.clone());
    let lan_server_handle = axum_server::Handle::new();
    let handle_clone = lan_server_handle.clone();
    let lan_server = axum_server::from_tcp_rustls(std_lan_listener, tls.rustls_config)?;
    let lan_task = tokio::spawn(async move {
        let _ = lan_server
            .handle(handle_clone)
            .serve(lan_router.into_make_service())
            .await;
    });

    let mdns = if enable_mdns {
        LanMdnsAdvertiser::start(&server_device_id, lan_addr.port(), &tls.cert_fingerprint_sha256).ok()
    } else {
        None
    };

    Ok(DaemonHandle {
        loopback_addr,
        lan_addr,
        auth_token,
        cert_fingerprint_sha256: tls.cert_fingerprint_sha256,
        server_device_id,
        state,
        loopback_task,
        lan_server_handle,
        lan_task,
        mdns,
    })
}

#[cfg(test)]
mod tests {
    use super::*;

    #[tokio::test]
    async fn loopback_health_requires_valid_bearer_token() {
        let repo = ScheduleRepository::open_in_memory().unwrap();
        let handle = spawn_daemon_servers(
            repo,
            "127.0.0.1:0".parse().unwrap(),
            "127.0.0.1:0".parse().unwrap(),
            false,
        )
        .await
        .unwrap();

        assert_eq!(handle.auth_token.len(), 64);
        let client = reqwest::Client::new();
        let url = format!("http://{}/api/v1/health", handle.loopback_addr);

        let unauth = client.get(&url).send().await.unwrap();
        assert_eq!(unauth.status(), reqwest::StatusCode::UNAUTHORIZED);

        let ok = client
            .get(&url)
            .bearer_auth(&handle.auth_token)
            .send()
            .await
            .unwrap();
        assert_eq!(ok.status(), reqwest::StatusCode::OK);
        let body: HealthResponse = ok.json().await.unwrap();
        assert_eq!(body.status, "ok");
        assert_eq!(body.service, "win-daemon");

        handle.shutdown().await;
    }
}
