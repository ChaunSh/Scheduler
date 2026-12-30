use std::sync::Arc;

use axum_server::tls_rustls::RustlsConfig;
use rcgen::{CertificateParams, DnType, KeyPair, SanType};
use rustls::pki_types::{CertificateDer, PrivateKeyDer, PrivatePkcs8KeyDer};
use rustls::ServerConfig;
use sync_engine::{list_local_lan_ips, sha256_hex};

pub struct GeneratedLanTls {
    pub rustls_config: RustlsConfig,
    pub cert_fingerprint_sha256: String,
    pub san_entries: Vec<String>,
}

/// Generates a self-signed TLS certificate covering `localhost`, `127.0.0.1`, and all local
/// private/VPN interface IPv4 addresses, returning its SHA-256 fingerprint for pairing pinning.
pub fn generate_lan_tls_config() -> anyhow::Result<GeneratedLanTls> {
    build_config(create_identity()?)
}

#[derive(serde::Serialize, serde::Deserialize)]
struct Identity {
    cert: Vec<u8>,
    key: Vec<u8>,
    names: Vec<String>,
}

// Store the certificate and key as a single current-user DPAPI blob. sync_meta
// stays local to the authority and never appears in a replica change set.
#[cfg(windows)]
fn protect(bytes: &[u8], encrypt: bool) -> anyhow::Result<Vec<u8>> {
    use std::ptr::{null, null_mut};
    use windows_sys::Win32::Foundation::LocalFree;
    use windows_sys::Win32::Security::Cryptography::{
        CryptProtectData, CryptUnprotectData, CRYPTPROTECT_UI_FORBIDDEN, CRYPT_INTEGER_BLOB,
    };
    let input = CRYPT_INTEGER_BLOB {
        cbData: bytes.len().try_into()?,
        pbData: bytes.as_ptr().cast_mut(),
    };
    let mut output = CRYPT_INTEGER_BLOB::default();
    // SAFETY: the input lives through this synchronous call. DPAPI returns an
    // allocated blob on success, copied and freed below using LocalFree.
    unsafe {
        let ok = if encrypt {
            CryptProtectData(&input, null(), null(), null(), null(), CRYPTPROTECT_UI_FORBIDDEN, &mut output)
        } else {
            CryptUnprotectData(&input, null_mut(), null(), null(), null(), CRYPTPROTECT_UI_FORBIDDEN, &mut output)
        };
        if ok == 0 {
            return Err(std::io::Error::last_os_error().into());
        }
        let result = std::slice::from_raw_parts(output.pbData, output.cbData as usize).to_vec();
        LocalFree(output.pbData.cast());
        Ok(result)
    }
}

#[cfg(windows)]
pub(crate) fn authority_tls(repo: &schedule_core::ScheduleRepository) -> anyhow::Result<GeneratedLanTls> {
    use base64::{engine::general_purpose::STANDARD, Engine};
    const META: &str = "lan_tls_dpapi_v1";
    let tx = repo.connection().unchecked_transaction()?;
    let identity = match sync_engine::get_meta(&tx, META)? {
        Some(blob) => serde_json::from_slice(&protect(&STANDARD.decode(blob)?, false)?)?,
        None => {
            let identity = create_identity()?;
            let sealed = protect(&serde_json::to_vec(&identity)?, true)?;
            sync_engine::set_meta(&tx, META, &STANDARD.encode(sealed))?;
            identity
        }
    };
    let config = build_config(identity)?;
    tx.commit()?;
    Ok(config)
}

fn create_identity() -> anyhow::Result<Identity> {
    let mut san_strings = vec!["localhost".to_string(), "127.0.0.1".to_string()];
    let mut params = CertificateParams::default();
    params
        .distinguished_name
        .push(DnType::CommonName, "Scheduler LAN Sync");
    params
        .subject_alt_names
        .push(SanType::DnsName("localhost".try_into()?));
    params
        .subject_alt_names
        .push(SanType::IpAddress("127.0.0.1".parse()?));

    for ip in list_local_lan_ips() {
        let s = ip.to_string();
        if !san_strings.contains(&s) {
            san_strings.push(s);
            params.subject_alt_names.push(SanType::IpAddress(ip));
        }
    }

    let key_pair = KeyPair::generate()?;
    let cert = params.self_signed(&key_pair)?;
    Ok(Identity { cert: cert.der().to_vec(), key: key_pair.serialize_der(), names: san_strings })
}

fn build_config(identity: Identity) -> anyhow::Result<GeneratedLanTls> {
    let cert_der_bytes = identity.cert;
    let cert_fingerprint_sha256 = sha256_hex(&cert_der_bytes);

    let cert_der = CertificateDer::from(cert_der_bytes);
    let key_der = PrivateKeyDer::Pkcs8(PrivatePkcs8KeyDer::from(identity.key));

    #[allow(deprecated)]
    let provider = Arc::new(rustls::crypto::ring::default_provider());
    let server_cfg = ServerConfig::builder_with_provider(provider)
        .with_safe_default_protocol_versions()?
        .with_no_client_auth()
        .with_single_cert(vec![cert_der], key_der)?;

    Ok(GeneratedLanTls {
        rustls_config: RustlsConfig::from_config(Arc::new(server_cfg)),
        cert_fingerprint_sha256,
        san_entries: identity.names,
    })
}
