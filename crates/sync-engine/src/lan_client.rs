use std::sync::{Arc, Mutex};

use rustls::client::danger::{HandshakeSignatureValid, ServerCertVerified, ServerCertVerifier};
use rustls::pki_types::{CertificateDer, ServerName, UnixTime};
use rustls::{ClientConfig, DigitallySignedStruct, SignatureScheme};

use crate::discovery::parse_manual_endpoint;
use crate::protocol::{
    compute_pairing_hmac_sha256, sha256_hex, PairRequest, PairResponse, SyncBatchRequest,
    SyncBatchResponse, SyncError,
};

/// TLS certificate verifier enforcing SHA-256 certificate pinning (or capturing the peer cert
/// fingerprint during initial one-time pairing so the HMAC proof binds it).
#[derive(Debug)]
struct PinnedCertVerifier {
    expected_sha256: Option<String>,
    observed_sha256: Arc<Mutex<Option<String>>>,
    provider: Arc<rustls::crypto::CryptoProvider>,
}

impl ServerCertVerifier for PinnedCertVerifier {
    fn verify_server_cert(
        &self,
        end_entity: &CertificateDer<'_>,
        _intermediates: &[CertificateDer<'_>],
        _server_name: &ServerName<'_>,
        _ocsp_response: &[u8],
        _now: UnixTime,
    ) -> Result<ServerCertVerified, rustls::Error> {
        let actual = sha256_hex(end_entity.as_ref());
        if let Ok(mut guard) = self.observed_sha256.lock() {
            *guard = Some(actual.clone());
        }
        if let Some(expected) = &self.expected_sha256 {
            if !actual.eq_ignore_ascii_case(expected) {
                return Err(rustls::Error::General("certificate pin mismatch".into()));
            }
        }
        Ok(ServerCertVerified::assertion())
    }

    fn verify_tls12_signature(
        &self,
        message: &[u8],
        cert: &CertificateDer<'_>,
        dss: &DigitallySignedStruct,
    ) -> Result<HandshakeSignatureValid, rustls::Error> {
        rustls::crypto::verify_tls12_signature(
            message,
            cert,
            dss,
            &self.provider.signature_verification_algorithms,
        )
    }

    fn verify_tls13_signature(
        &self,
        message: &[u8],
        cert: &CertificateDer<'_>,
        dss: &DigitallySignedStruct,
    ) -> Result<HandshakeSignatureValid, rustls::Error> {
        rustls::crypto::verify_tls13_signature(
            message,
            cert,
            dss,
            &self.provider.signature_verification_algorithms,
        )
    }

    fn supported_verify_schemes(&self) -> Vec<SignatureScheme> {
        self.provider
            .signature_verification_algorithms
            .supported_schemes()
    }
}

fn build_pinned_http_client(
    expected_sha256: Option<String>,
) -> Result<(reqwest::Client, Arc<Mutex<Option<String>>>), SyncError> {
    #[allow(deprecated)]
    let provider = Arc::new(rustls::crypto::ring::default_provider());
    let observed = Arc::new(Mutex::new(None));
    let verifier = Arc::new(PinnedCertVerifier {
        expected_sha256,
        observed_sha256: observed.clone(),
        provider: provider.clone(),
    });
    let tls_config = ClientConfig::builder_with_provider(provider)
        .with_safe_default_protocol_versions()
        .map_err(|e| SyncError::InvalidEndpoint(e.to_string()))?
        .dangerous()
        .with_custom_certificate_verifier(verifier)
        .with_no_client_auth();

    let client = reqwest::Client::builder()
        .https_only(true)
        .no_proxy()
        .redirect(reqwest::redirect::Policy::none())
        .connect_timeout(std::time::Duration::from_secs(4))
        .timeout(std::time::Duration::from_secs(30))
        .use_preconfigured_tls(tls_config)
        .build()?;
    Ok((client, observed))
}

#[derive(Debug, Clone)]
pub struct LanSyncHttpClient {
    base_url: String,
    device_token: String,
    http: reqwest::Client,
    pub pinned_cert_sha256: String,
    observed: Arc<Mutex<Option<String>>>,
}

// reqwest wraps TLS verifier failures as transport errors. Recover the
// specific mismatch without parsing implementation-dependent error strings.
fn transport_error(
    error: reqwest::Error, expected: Option<&str>, observed: &Mutex<Option<String>>,
) -> SyncError {
    if let (Some(expected), Some(actual)) = (expected, observed.lock().ok().and_then(|v| v.clone())) {
        if !actual.eq_ignore_ascii_case(expected) {
            return SyncError::CertificatePinMismatch { expected: expected.into(), actual };
        }
    }
    SyncError::Http(error)
}

impl LanSyncHttpClient {
    /// Check only the existing protected health route. No code, bearer token
    /// or calendar is sent. An anonymous request must be challenged.
    pub async fn probe(endpoint: &str, pin: Option<String>) -> Result<(), SyncError> {
        let resolved = parse_manual_endpoint(endpoint)?;
        let (http, observed) = build_pinned_http_client(pin.clone())?;
        let mut response = http.get(format!("{}/lan/v1/ping", resolved.base_url))
            .timeout(std::time::Duration::from_secs(4))
            .send().await.map_err(|e| transport_error(e, pin.as_deref(), &observed))?;
        if response.status() != reqwest::StatusCode::UNAUTHORIZED {
            return Err(SyncError::WrongService);
        }
        // Match the Scheduler challenge, not a proxy's unrelated HTTP 401.
        let challenge = b"missing bearer token";
        let mut received = 0;
        while let Some(bytes) = response.chunk().await? {
            if !challenge[received..].starts_with(&bytes) {
                return Err(SyncError::WrongService);
            }
            received += bytes.len();
        }
        if received != challenge.len() { return Err(SyncError::WrongService); }
        Ok(())
    }

    pub fn new(
        endpoint: &str,
        device_token: impl Into<String>,
        pinned_cert_sha256: impl Into<String>,
    ) -> Result<Self, SyncError> {
        let resolved = parse_manual_endpoint(endpoint)?;
        let pin = pinned_cert_sha256.into();
        let (http, observed) = build_pinned_http_client(Some(pin.clone()))?;
        Ok(Self {
            base_url: resolved.base_url,
            device_token: device_token.into(),
            http,
            pinned_cert_sha256: pin,
            observed,
        })
    }

    /// Performs initial pairing over HTTPS using a 6-digit one-time code, verifies the HMAC
    /// proof binding the code to the server's observed TLS certificate SHA-256, and returns
    /// a pinned client ready for ongoing `/lan/v1/sync`.
    pub async fn pair(
        endpoint: &str,
        req: &PairRequest,
    ) -> Result<(Self, PairResponse), SyncError> {
        Self::pair_with_pin(endpoint, req, None).await
    }

    /// The Windows QR ticket carries the full pin. Check it in the TLS handshake
    /// before disclosing the one-time pairing code.
    pub async fn pair_with_pin(
        endpoint: &str,
        req: &PairRequest,
        pin: Option<String>,
    ) -> Result<(Self, PairResponse), SyncError> {
        let resolved = parse_manual_endpoint(endpoint)?;
        let (http, observed) = build_pinned_http_client(pin.clone())?;
        let resp = http
            .post(format!("{}/lan/v1/pair", resolved.base_url))
            .json(req)
            .send()
            .await.map_err(|e| transport_error(e, pin.as_deref(), &observed))?;
        let status = resp.status();
        if status == reqwest::StatusCode::UNAUTHORIZED {
            return Err(SyncError::Unauthorized);
        }
        if status == reqwest::StatusCode::TOO_MANY_REQUESTS {
            return Err(SyncError::RateLimited);
        }
        let pair_resp: PairResponse = resp.error_for_status()?.json().await?;
        let observed_fp = observed
            .lock()
            .ok()
            .and_then(|g| g.clone())
            .ok_or_else(|| SyncError::InvalidEndpoint("missing peer TLS certificate".into()))?;
        if !observed_fp.eq_ignore_ascii_case(&pair_resp.cert_fingerprint_sha256) {
            return Err(SyncError::CertificatePinMismatch {
                expected: pair_resp.cert_fingerprint_sha256,
                actual: observed_fp,
            });
        }
        let expected_hmac = compute_pairing_hmac_sha256(
            &req.pairing_code,
            &observed_fp,
            &pair_resp.device_token,
        );
        if expected_hmac != pair_resp.hmac_proof_hex {
            return Err(SyncError::PairingProofMismatch);
        }
        let pinned_client = Self::new(
            &resolved.base_url,
            pair_resp.device_token.clone(),
            observed_fp,
        )?;
        Ok((pinned_client, pair_resp))
    }

    pub async fn ping(&self) -> Result<(), SyncError> {
        let resp = self
            .http
            .get(format!("{}/lan/v1/ping", self.base_url))
            .bearer_auth(&self.device_token)
            .send()
            .await.map_err(|e| transport_error(e, Some(&self.pinned_cert_sha256), &self.observed))?;
        if resp.status() == reqwest::StatusCode::UNAUTHORIZED {
            return Err(SyncError::Unauthorized);
        }
        resp.error_for_status()?;
        Ok(())
    }

    /// Fetch one bounded page over the same pinned connection as pairing.
    pub async fn display_agenda(
        &self, tzid: &str, known: Option<&str>, page: Option<&str>,
    ) -> Result<Vec<u8>, SyncError> {
        self.display_agenda_limited(tzid, known, page, None).await
    }

    pub async fn display_agenda_limited(
        &self, tzid: &str, known: Option<&str>, page: Option<&str>, max_bytes: Option<usize>,
    ) -> Result<Vec<u8>, SyncError> {
        let mut request = self.http.get(format!("{}{}", self.base_url, crate::display::PATH))
            .bearer_auth(&self.device_token).query(&[("tzid", tzid)]);
        if let Some(limit) = max_bytes { request = request.query(&[("max_bytes", limit)]); }
        if let Some(known) = known { request = request.query(&[("known", known)]); }
        if let Some(page) = page { request = request.query(&[("page", page)]); }
        let mut response = request.send().await
            .map_err(|e| transport_error(e, Some(&self.pinned_cert_sha256), &self.observed))?
            .error_for_status()?;
        let mut bytes = Vec::new();
        while let Some(chunk) = response.chunk().await? {
            if bytes.len() + chunk.len() > max_bytes.unwrap_or(crate::display::MAX_BODY).min(crate::display::MAX_BODY) {
                return Err(SyncError::InvalidEndpoint("oversize agenda".into()));
            }
            bytes.extend_from_slice(&chunk);
        }
        Ok(bytes)
    }

    pub async fn sync(&self, batch: &SyncBatchRequest) -> Result<SyncBatchResponse, SyncError> {
        let resp = self
            .http
            .post(format!("{}/lan/v1/sync", self.base_url))
            .bearer_auth(&self.device_token)
            .json(batch)
            .send()
            .await.map_err(|e| transport_error(e, Some(&self.pinned_cert_sha256), &self.observed))?;
        if resp.status() == reqwest::StatusCode::UNAUTHORIZED {
            return Err(SyncError::Unauthorized);
        }
        Ok(resp.error_for_status()?.json().await?)
    }
}
