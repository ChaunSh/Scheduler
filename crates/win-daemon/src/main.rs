use std::env;
use std::fs;
use std::net::SocketAddr;
use std::path::PathBuf;

use schedule_core::ScheduleRepository;
use tracing::info;

#[tokio::main]
async fn main() -> anyhow::Result<()> {
    let args: Vec<String> = env::args().collect();
    let mut db_path: Option<PathBuf> = None;
    let mut loopback_port: u16 = 0;
    let mut lan_port: u16 = 0;
    let mut token_file: Option<PathBuf> = None;
    let mut enable_mdns = true;
    let mut managed = false;

    let mut i = 1;
    while i < args.len() {
        match args[i].as_str() {
            "--db" if i + 1 < args.len() => {
                db_path = Some(PathBuf::from(&args[i + 1]));
                i += 2;
            }
            "--port" if i + 1 < args.len() => {
                loopback_port = args[i + 1].parse()?;
                i += 2;
            }
            "--lan-port" if i + 1 < args.len() => {
                lan_port = args[i + 1].parse()?;
                i += 2;
            }
            "--token-file" if i + 1 < args.len() => {
                token_file = Some(PathBuf::from(&args[i + 1]));
                i += 2;
            }
            "--managed-modules" => {
                managed = true;
                i += 1;
            }
            "--no-mdns" => {
                enable_mdns = false;
                i += 1;
            }
            _ => {
                i += 1;
            }
        }
    }

    let module_dir = db_path.as_deref().and_then(std::path::Path::parent).map(|dir| dir.join("modules"));
    let policy = match module_dir {
        Some(ref root) if managed || root.join("catalog.json").exists() || root.join("write.lock").exists() =>
            win_daemon::modules::ModulePolicy::managed(root.clone()),
        _ if managed => anyhow::bail!("--managed-modules requires --db"),
        _ => win_daemon::modules::ModulePolicy::default(),
    };

    let (repo, ai_mail) = match db_path {
        Some(path) => {
            let parent = path.parent().unwrap_or_else(|| std::path::Path::new("."));
            let ai_db = parent.join("ai_mail.db");
            let cache_dir = parent.join("cache");
            (
                ScheduleRepository::open_path(&path)?,
                win_ai_mail::AiMailService::open_path(
                    ai_db,
                    cache_dir,
                    std::sync::Arc::new(win_ai_mail::WindowsCredentialStore),
                )?,
            )
        }
        None => {
            let cache_dir = std::env::temp_dir().join("scheduler-daemon-cache");
            (
                ScheduleRepository::open_in_memory()?,
                win_ai_mail::AiMailService::open_in_memory(
                    cache_dir,
                    std::sync::Arc::new(win_ai_mail::WindowsCredentialStore),
                )?,
            )
        }
    };

    let loopback_bind: SocketAddr = format!("127.0.0.1:{loopback_port}").parse()?;
    let lan_bind: SocketAddr = format!("0.0.0.0:{lan_port}").parse()?;
    let handle = win_daemon::spawn_with_modules(
        repo,
        ai_mail,
        loopback_bind,
        lan_bind,
        enable_mdns,
        policy,
    )
    .await?;

    let ready_json = serde_json::json!({
        "event": "daemon_ready",
        "module_api": if managed { 1 } else { 0 },
        "loopback_addr": handle.loopback_addr.to_string(),
        "lan_addr": handle.lan_addr.to_string(),
        "server_device_id": handle.server_device_id,
        "bearer_token": handle.auth_token,
        "cert_fingerprint_sha256": handle.cert_fingerprint_sha256,
    });

    if let Some(tf) = token_file {
        fs::write(tf, serde_json::to_string_pretty(&ready_json)?)?;
    }
    println!("{ready_json}");
    info!(
        "win-daemon loopback=http://{} lan=https://{}",
        handle.loopback_addr, handle.lan_addr
    );

    tokio::signal::ctrl_c().await?;
    handle.shutdown().await;
    Ok(())
}
