use std::collections::HashMap;
use std::time::Duration;

use base64::engine::general_purpose::URL_SAFE_NO_PAD;
use base64::Engine;
use serde::{Deserialize, Serialize};
use sha2::{Digest, Sha256};
use thiserror::Error;
use tokio::io::{AsyncReadExt, AsyncWriteExt};
use tokio::net::TcpListener;
use url::Url;
use uuid::Uuid;

/// Mozilla Thunderbird's public Microsoft Entra ID / M365 Client ID (verified).
/// Users may override this in Settings if their tenant requires a custom app registration.
pub const THUNDERBIRD_CLIENT_ID: &str = "9e5f94bc-e8a4-4e73-b8be-63364c29d753";
pub const DEFAULT_M365_SCOPES: &str =
    "https://outlook.office.com/IMAP.AccessAsUser.All offline_access";

#[derive(Debug, Error)]
pub enum OAuthError {
    #[error("invalid redirect uri: {0}")]
    InvalidRedirectUri(String),
    #[error("state mismatch (possible CSRF)")]
    StateMismatch,
    #[error("oauth provider returned error '{error}': {description:?}")]
    ProviderError {
        error: String,
        description: Option<String>,
    },
    #[error("authorization callback missing code parameter")]
    MissingCode,
    #[error("io error: {0}")]
    Io(#[from] std::io::Error),
    #[error("http error: {0}")]
    Http(#[from] reqwest::Error),
    #[error("token endpoint error ({status}): {body}")]
    TokenExchangeFailed { status: u16, body: String },
    #[error("browser launch error: {0}")]
    BrowserLaunch(String),
    #[error("callback timed out after {0}s")]
    Timeout(u64),
}

#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct M365OAuthConfig {
    pub client_id: String,
    pub tenant: String,
    pub redirect_uri: String,
    pub scopes: String,
    /// Overridable base URL for automated local self-tests (default: `https://login.microsoftonline.com`).
    pub authority_base_url: String,
}

impl Default for M365OAuthConfig {
    fn default() -> Self {
        Self {
            client_id: THUNDERBIRD_CLIENT_ID.to_string(),
            tenant: "common".to_string(),
            redirect_uri: "http://localhost:0".to_string(),
            scopes: DEFAULT_M365_SCOPES.to_string(),
            authority_base_url: "https://login.microsoftonline.com".to_string(),
        }
    }
}

impl M365OAuthConfig {
    pub fn authorize_endpoint(&self) -> String {
        format!(
            "{}/{}/oauth2/v2.0/authorize",
            self.authority_base_url.trim_end_matches('/'),
            self.tenant.trim()
        )
    }

    pub fn token_endpoint(&self) -> String {
        format!(
            "{}/{}/oauth2/v2.0/token",
            self.authority_base_url.trim_end_matches('/'),
            self.tenant.trim()
        )
    }
}

#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct OAuthTokenResponse {
    pub token_type: Option<String>,
    pub scope: Option<String>,
    pub expires_in: Option<u64>,
    pub access_token: String,
    pub refresh_token: Option<String>,
}

/// Generates a 64-byte URL-safe PKCE code verifier (RFC 7636) using OS-backed CSPRNG UUIDv4 entropy.
pub fn generate_pkce_verifier() -> String {
    let mut bytes = Vec::with_capacity(64);
    for _ in 0..4 {
        bytes.extend_from_slice(Uuid::new_v4().as_bytes());
    }
    URL_SAFE_NO_PAD.encode(bytes)
}

/// Computes RFC 7636 `S256` code challenge: `BASE64URL(SHA256(ASCII(verifier)))`.
pub fn compute_pkce_s256_challenge(verifier: &str) -> String {
    let digest = Sha256::digest(verifier.as_bytes());
    URL_SAFE_NO_PAD.encode(digest)
}

pub fn build_authorization_url(
    config: &M365OAuthConfig,
    redirect_uri: &str,
    state: &str,
    code_challenge: &str,
    login_hint: Option<&str>,
) -> Result<String, OAuthError> {
    let mut url = Url::parse(&config.authorize_endpoint())
        .map_err(|e| OAuthError::InvalidRedirectUri(e.to_string()))?;
    {
        let mut qp = url.query_pairs_mut();
        qp.append_pair("client_id", &config.client_id);
        qp.append_pair("response_type", "code");
        qp.append_pair("redirect_uri", redirect_uri);
        qp.append_pair("response_mode", "query");
        qp.append_pair("scope", &config.scopes);
        qp.append_pair("state", state);
        qp.append_pair("code_challenge", code_challenge);
        qp.append_pair("code_challenge_method", "S256");
        if let Some(hint) = login_hint {
            if !hint.trim().is_empty() {
                qp.append_pair("login_hint", hint.trim());
            }
        }
    }
    Ok(url.to_string())
}

/// Parses an OAuth2 callback URL (either full `https://localhost/?code=...&state=...` or raw query).
pub fn parse_callback_query(callback_url_or_query: &str, expected_state: &str) -> Result<String, OAuthError> {
    let trimmed = callback_url_or_query.trim();
    let query = if trimmed.starts_with("http://") || trimmed.starts_with("https://") {
        let parsed = Url::parse(trimmed)
            .map_err(|e| OAuthError::InvalidRedirectUri(e.to_string()))?;
        parsed.query().unwrap_or("").to_string()
    } else if let Some((_, q)) = trimmed.split_once('?') {
        q.to_string()
    } else {
        trimmed.to_string()
    };

    let params: HashMap<String, String> = form_urlencoded::parse(query.as_bytes())
        .into_owned()
        .collect();

    if let Some(err) = params.get("error") {
        return Err(OAuthError::ProviderError {
            error: err.clone(),
            description: params.get("error_description").cloned(),
        });
    }

    let state = params.get("state").map(String::as_str).unwrap_or("");
    if state != expected_state {
        return Err(OAuthError::StateMismatch);
    }

    params
        .get("code")
        .filter(|c| !c.is_empty())
        .cloned()
        .ok_or(OAuthError::MissingCode)
}

/// Binds a loopback listener (`127.0.0.1:0` or specified port) and waits for the browser redirect.
pub async fn await_loopback_callback(
    listener: TcpListener,
    expected_state: &str,
    timeout_secs: u64,
) -> Result<String, OAuthError> {
    let (mut stream, _) = tokio::time::timeout(Duration::from_secs(timeout_secs), listener.accept())
        .await
        .map_err(|_| OAuthError::Timeout(timeout_secs))??;

    let mut buf = vec![0u8; 8192];
    let n = stream.read(&mut buf).await?;
    let request = String::from_utf8_lossy(&buf[..n]);
    let request_line = request.lines().next().unwrap_or("");
    let target = request_line.split_whitespace().nth(1).unwrap_or("/");
    let result = parse_callback_query(target, expected_state);

    let (status, body) = match &result {
        Ok(_) => (
            "200 OK",
            "<html><meta charset='utf-8'><body style='font-family:system-ui;padding:32px'><h2>Authorization Complete / 授权已完成</h2><p>You can close this window and return to Scheduler. 您可以关闭此窗口并返回应用。</p></body></html>",
        ),
        Err(e) => (
            "400 Bad Request",
            if e.to_string().contains("state") {
                "<html><meta charset='utf-8'><body><h2>State Mismatch / 状态校验失败</h2></body></html>"
            } else {
                "<html><meta charset='utf-8'><body><h2>Authorization Failed / 授权失败</h2></body></html>"
            },
        ),
    };
    let response = format!(
        "HTTP/1.1 {status}\r\nContent-Type: text/html; charset=utf-8\r\nContent-Length: {}\r\nConnection: close\r\n\r\n{body}",
        body.len()
    );
    let _ = stream.write_all(response.as_bytes()).await;
    let _ = stream.flush().await;
    result
}

pub async fn exchange_authorization_code(
    http: &reqwest::Client,
    config: &M365OAuthConfig,
    redirect_uri: &str,
    code: &str,
    code_verifier: &str,
) -> Result<OAuthTokenResponse, OAuthError> {
    let params = [
        ("client_id", config.client_id.as_str()),
        ("grant_type", "authorization_code"),
        ("code", code),
        ("redirect_uri", redirect_uri),
        ("code_verifier", code_verifier),
        ("scope", config.scopes.as_str()),
    ];
    let resp = http
        .post(config.token_endpoint())
        .form(&params)
        .send()
        .await?;
    let status = resp.status();
    let body = resp.text().await?;
    if !status.is_success() {
        return Err(OAuthError::TokenExchangeFailed {
            status: status.as_u16(),
            body,
        });
    }
    serde_json::from_str(&body).map_err(|e| OAuthError::TokenExchangeFailed {
        status: status.as_u16(),
        body: format!("invalid token json: {e} ({body})"),
    })
}

pub async fn refresh_access_token(
    http: &reqwest::Client,
    config: &M365OAuthConfig,
    refresh_token: &str,
) -> Result<OAuthTokenResponse, OAuthError> {
    let params = [
        ("client_id", config.client_id.as_str()),
        ("grant_type", "refresh_token"),
        ("refresh_token", refresh_token),
        ("scope", config.scopes.as_str()),
    ];
    let resp = http
        .post(config.token_endpoint())
        .form(&params)
        .send()
        .await?;
    let status = resp.status();
    let body = resp.text().await?;
    if !status.is_success() {
        return Err(OAuthError::TokenExchangeFailed {
            status: status.as_u16(),
            body,
        });
    }
    serde_json::from_str(&body).map_err(|e| OAuthError::TokenExchangeFailed {
        status: status.as_u16(),
        body: format!("invalid token json: {e} ({body})"),
    })
}

/// Opens the system browser to complete interactive M365 OAuth2 login using a loopback listener.
pub async fn run_interactive_browser_login(
    config: &M365OAuthConfig,
    login_hint: Option<&str>,
    timeout_secs: u64,
) -> Result<OAuthTokenResponse, OAuthError> {
    let parsed_redirect = Url::parse(&config.redirect_uri)
        .map_err(|e| OAuthError::InvalidRedirectUri(e.to_string()))?;
    let port = parsed_redirect.port().unwrap_or(0);
    let listener = TcpListener::bind(("127.0.0.1", port)).await?;
    let bound_port = listener.local_addr()?.port();
    let effective_redirect = format!("http://localhost:{bound_port}");

    let state = Uuid::new_v4().to_string();
    let verifier = generate_pkce_verifier();
    let challenge = compute_pkce_s256_challenge(&verifier);
    let auth_url = build_authorization_url(config, &effective_redirect, &state, &challenge, login_hint)?;

    open::that(&auth_url).map_err(|e| OAuthError::BrowserLaunch(e.to_string()))?;
    let code = await_loopback_callback(listener, &state, timeout_secs).await?;

    let http = reqwest::Client::builder()
        .connect_timeout(Duration::from_secs(15))
        .timeout(Duration::from_secs(60))
        .build()
        .unwrap_or_else(|_| reqwest::Client::new());
    exchange_authorization_code(&http, config, &effective_redirect, &code, &verifier).await
}
