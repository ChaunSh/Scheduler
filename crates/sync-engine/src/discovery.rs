use std::net::IpAddr;
use std::time::{Duration, Instant};

use mdns_sd::{ServiceDaemon, ServiceEvent, ServiceInfo};
use serde::{Deserialize, Serialize};
use url::Url;

use crate::protocol::SyncError;

pub const MDNS_SERVICE_TYPE: &str = "_scheduler-sync._tcp.local.";

#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
pub struct ResolvedSyncEndpoint {
    pub base_url: String,
    pub host: String,
    pub port: u16,
}

#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
pub struct DiscoveredPeer {
    pub instance_name: String,
    pub host_name: String,
    pub addresses: Vec<String>,
    pub port: u16,
    pub server_device_id: Option<String>,
    pub cert_fingerprint_prefix: Option<String>,
}

/// Parses a manually entered `IP:Port` (IPv4, Tailscale `100.x`, IPv6 `[::1]:port`, hostname:port,
/// or full `https://...` URL) into a normalized HTTPS base URL.
pub fn parse_manual_endpoint(raw: &str) -> Result<ResolvedSyncEndpoint, SyncError> {
    let trimmed = raw.trim().trim_end_matches('/');
    if trimmed.is_empty() {
        return Err(SyncError::InvalidEndpoint("endpoint cannot be empty".into()));
    }
    let with_scheme = if trimmed.contains("://") {
        trimmed.to_string()
    } else {
        format!("https://{trimmed}")
    };
    let parsed = Url::parse(&with_scheme)
        .map_err(|_| SyncError::InvalidEndpoint("invalid sync address".into()))?;
    if parsed.scheme() != "https" || !parsed.username().is_empty() || parsed.password().is_some()
        || parsed.path() != "/" || parsed.query().is_some() || parsed.fragment().is_some()
    {
        return Err(SyncError::InvalidEndpoint("expected HTTPS host and port only".into()));
    }
    let host = parsed
        .host_str()
        .ok_or_else(|| SyncError::InvalidEndpoint("missing host".into()))?
        .to_string();
    let port = parsed
        .port()
        .or_else(|| trimmed.ends_with(":443").then_some(443))
        .filter(|p| *p != 0)
        .ok_or_else(|| SyncError::InvalidEndpoint("missing port".into()))?;
    let scheme = parsed.scheme();
    let base_url = format!("{scheme}://{host}:{port}");
    Ok(ResolvedSyncEndpoint {
        base_url,
        host,
        port,
    })
}

/// Returns candidate local IPv4 addresses (LAN + Tailscale/virtual VPN) suitable for display/SANs.
pub fn list_local_lan_ips() -> Vec<IpAddr> {
    let mut out = Vec::new();
    if let Ok(ifaces) = if_addrs::get_if_addrs() {
        for iface in ifaces {
            let ip = iface.ip();
            if ip.is_loopback() || ip.is_unspecified() {
                continue;
            }
            if let IpAddr::V4(v4) = ip {
                if v4.is_private() || v4.is_link_local() || (v4.octets()[0] == 100 && (64..=127).contains(&v4.octets()[1])) {
                    out.push(ip);
                }
            }
        }
    }
    out.sort_by_key(|ip| ip.to_string());
    out.dedup();
    out
}

pub struct LanMdnsAdvertiser {
    daemon: ServiceDaemon,
    fullname: String,
}

impl LanMdnsAdvertiser {
    pub fn start(
        server_device_id: &str,
        port: u16,
        cert_fingerprint_sha256: &str,
    ) -> Result<Self, SyncError> {
        let daemon = ServiceDaemon::new().map_err(|e| SyncError::Discovery(e.to_string()))?;
        let short_id: String = server_device_id.chars().take(8).collect();
        let instance_name = format!("scheduler-{short_id}");
        let host_name = format!("scheduler-{short_id}.local.");
        let fp_prefix: String = cert_fingerprint_sha256.chars().take(16).collect();
        let props = [
            ("device_id", server_device_id),
            ("fp", fp_prefix.as_str()),
            ("proto", "v1"),
        ];
        let info = ServiceInfo::new(
            MDNS_SERVICE_TYPE,
            &instance_name,
            &host_name,
            (),
            port,
            &props[..],
        )
        .map_err(|e| SyncError::Discovery(e.to_string()))?
        .enable_addr_auto();
        let fullname = info.get_fullname().to_string();
        daemon
            .register(info)
            .map_err(|e| SyncError::Discovery(e.to_string()))?;
        Ok(Self { daemon, fullname })
    }

    pub fn stop(self) {
        let _ = self.daemon.unregister(&self.fullname);
        let _ = self.daemon.shutdown();
    }
}

pub fn discover_lan_peers(timeout: Duration) -> Result<Vec<DiscoveredPeer>, SyncError> {
    let daemon = ServiceDaemon::new().map_err(|e| SyncError::Discovery(e.to_string()))?;
    let rx = daemon
        .browse(MDNS_SERVICE_TYPE)
        .map_err(|e| SyncError::Discovery(e.to_string()))?;
    let deadline = Instant::now() + timeout;
    let mut peers = Vec::new();
    while Instant::now() < deadline {
        let remain = deadline.saturating_duration_since(Instant::now());
        match rx.recv_timeout(remain) {
            Ok(ServiceEvent::ServiceResolved(info)) => {
                let addrs = info
                    .get_addresses()
                    .iter()
                    .map(|a| a.to_string())
                    .collect::<Vec<_>>();
                peers.push(DiscoveredPeer {
                    instance_name: info.get_fullname().to_string(),
                    host_name: info.get_hostname().to_string(),
                    addresses: addrs,
                    port: info.get_port(),
                    server_device_id: info.get_property_val_str("device_id").map(str::to_string),
                    cert_fingerprint_prefix: info.get_property_val_str("fp").map(str::to_string),
                });
            }
            Ok(_) => {}
            Err(_) => break,
        }
    }
    let _ = daemon.shutdown();
    Ok(peers)
}
