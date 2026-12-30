use std::collections::HashMap;
use std::sync::Arc;

use anyhow::{bail, Context, Result};
use base64::engine::general_purpose::STANDARD;
use base64::Engine;
use rcgen::generate_simple_self_signed;
use rustls::pki_types::{CertificateDer, PrivateKeyDer, PrivatePkcs8KeyDer};
use rustls::{ClientConfig, RootCertStore, ServerConfig};
use sha2::{Digest, Sha256};
use tokio::io::{AsyncBufReadExt, AsyncWriteExt, BufReader};
use tokio::net::TcpListener;
use tokio_rustls::TlsAcceptor;
use uuid::Uuid;

use crate::imap_client::{ImapClient, ImapConfig, ImapTlsMode};
use crate::oauth_m365::{
    await_loopback_callback, build_authorization_url, compute_pkce_s256_challenge,
    exchange_authorization_code, generate_pkce_verifier, refresh_access_token, M365OAuthConfig,
    THUNDERBIRD_CLIENT_ID,
};

#[derive(Debug, Clone)]
pub struct SelfTestReport {
    pub name: String,
    pub details: Vec<String>,
}

fn build_ephemeral_tls_pair() -> Result<(Arc<ServerConfig>, Arc<ClientConfig>)> {
    let cert = generate_simple_self_signed(vec!["localhost".to_string()])
        .context("generate self-signed cert")?;
    let cert_der = CertificateDer::from(cert.cert.der().to_vec());
    let key_der = PrivateKeyDer::Pkcs8(PrivatePkcs8KeyDer::from(cert.signing_key.serialize_der()));

    // Intentionally use the pure-Rust `ring` crypto provider for local self-tests.
    #[allow(deprecated)]
    let provider = Arc::new(rustls::crypto::ring::default_provider());
    let server_cfg = ServerConfig::builder_with_provider(provider.clone())
        .with_safe_default_protocol_versions()?
        .with_no_client_auth()
        .with_single_cert(vec![cert_der.clone()], key_der)?;

    let mut roots = RootCertStore::empty();
    roots.add(cert_der)?;
    let client_cfg = ClientConfig::builder_with_provider(provider)
        .with_safe_default_protocol_versions()?
        .with_root_certificates(roots)
        .with_no_client_auth();

    Ok((Arc::new(server_cfg), Arc::new(client_cfg)))
}

async fn handle_mock_imap_session<S>(
    stream: S,
    expected_xoauth2: Option<(String, String)>,
    expected_login: Option<(String, String)>,
) -> Result<()>
where
    S: tokio::io::AsyncRead + tokio::io::AsyncWrite + Unpin,
{
    let mut reader = BufReader::new(stream);
    reader
        .get_mut()
        .write_all(b"* OK Scheduler Mock IMAP Ready\r\n")
        .await?;
    reader.get_mut().flush().await?;

    let mut line = String::new();
    let mut authed = false;
    loop {
        line.clear();
        if reader.read_line(&mut line).await? == 0 {
            break;
        }
        let trimmed = line.trim_end_matches(&['\r', '\n'][..]);
        if trimmed.is_empty() {
            continue;
        }
        let mut parts = trimmed.splitn(3, ' ');
        let tag = parts.next().unwrap_or("A0");
        let cmd = parts.next().unwrap_or("").to_ascii_uppercase();
        let args = parts.next().unwrap_or("");

        match cmd.as_str() {
            "CAPABILITY" => {
                let resp = format!(
                    "* CAPABILITY IMAP4rev1 AUTH=XOAUTH2 ID\r\n{tag} OK CAPABILITY completed\r\n"
                );
                reader.get_mut().write_all(resp.as_bytes()).await?;
            }
            "AUTHENTICATE" => {
                let mut ap = args.splitn(2, ' ');
                let mech = ap.next().unwrap_or("");
                let b64 = ap.next().unwrap_or("");
                if mech.eq_ignore_ascii_case("XOAUTH2") {
                    if let Some((ref exp_email, ref exp_tok)) = expected_xoauth2 {
                        let expected_raw = format!("user={exp_email}\x01auth=Bearer {exp_tok}\x01\x01");
                        if b64 == STANDARD.encode(expected_raw.as_bytes()) {
                            authed = true;
                            reader
                                .get_mut()
                                .write_all(format!("{tag} OK AUTHENTICATE completed\r\n").as_bytes())
                                .await?;
                        } else {
                            let err_json = r#"{"status":"401","schemes":"Bearer","scope":"IMAP.AccessAsUser.All"}"#;
                            let err_b64 = STANDARD.encode(err_json.as_bytes());
                            reader
                                .get_mut()
                                .write_all(format!("+ {err_b64}\r\n").as_bytes())
                                .await?;
                            reader.get_mut().flush().await?;
                            let mut ack = String::new();
                            let _ = reader.read_line(&mut ack).await?;
                            reader
                                .get_mut()
                                .write_all(format!("{tag} NO AUTHENTICATE failed\r\n").as_bytes())
                                .await?;
                        }
                    } else {
                        reader
                            .get_mut()
                            .write_all(format!("{tag} NO XOAUTH2 not enabled\r\n").as_bytes())
                            .await?;
                    }
                }
            }
            "LOGIN" => {
                if let Some((ref u, ref p)) = expected_login {
                    let expected = format!("\"{u}\" \"{p}\"");
                    if args == expected {
                        authed = true;
                        reader
                            .get_mut()
                            .write_all(format!("{tag} OK LOGIN completed\r\n").as_bytes())
                            .await?;
                    } else {
                        reader
                            .get_mut()
                            .write_all(format!("{tag} NO Invalid credentials\r\n").as_bytes())
                            .await?;
                    }
                } else {
                    reader
                        .get_mut()
                        .write_all(format!("{tag} NO LOGIN disabled\r\n").as_bytes())
                        .await?;
                }
            }
            "ID" => {
                reader
                    .get_mut()
                    .write_all(format!("* ID (\"name\" \"MockIMAP\")\r\n{tag} OK ID completed\r\n").as_bytes())
                    .await?;
            }
            "EXAMINE" => {
                if !authed {
                    reader
                        .get_mut()
                        .write_all(format!("{tag} NO Not authenticated\r\n").as_bytes())
                        .await?;
                } else {
                    let resp = format!(
                        "* 2 EXISTS\r\n* FLAGS (\\Seen)\r\n{tag} OK [READ-ONLY] EXAMINE completed\r\n"
                    );
                    reader.get_mut().write_all(resp.as_bytes()).await?;
                }
            }
            "UID" => {
                let up = args.to_ascii_uppercase();
                if up.starts_with("SEARCH") {
                    let resp = format!("* SEARCH 101 102\r\n{tag} OK UID SEARCH completed\r\n");
                    reader.get_mut().write_all(resp.as_bytes()).await?;
                } else if up.starts_with("FETCH") {
                    let resp = concat!(
                        "* 1 FETCH (UID 101 BODY[HEADER.FIELDS (SUBJECT FROM DATE)] {98}\r\n",
                        "Subject: COMP 2011 Midterm Venue Changed\r\n",
                        "From: desmond@ust.hk\r\n",
                        "Date: Mon, 12 Oct 2026 09:00:00 +0800\r\n",
                        "\r\n",
                        ")\r\n",
                        "* 2 FETCH (UID 102 BODY[HEADER.FIELDS (SUBJECT FROM DATE)] {95}\r\n",
                        "Subject: Fall 2026 Academic Calendar Update\r\n",
                        "From: arr@ust.hk\r\n",
                        "Date: Tue, 13 Oct 2026 14:30:00 +0800\r\n",
                        "\r\n",
                        ")\r\n",
                    );
                    reader.get_mut().write_all(resp.as_bytes()).await?;
                    reader
                        .get_mut()
                        .write_all(format!("{tag} OK UID FETCH completed\r\n").as_bytes())
                        .await?;
                }
            }
            "LOGOUT" => {
                reader
                    .get_mut()
                    .write_all(format!("* BYE Logging out\r\n{tag} OK LOGOUT completed\r\n").as_bytes())
                    .await?;
                reader.get_mut().flush().await?;
                break;
            }
            _ => {
                reader
                    .get_mut()
                    .write_all(format!("{tag} BAD Unknown command\r\n").as_bytes())
                    .await?;
            }
        }
        reader.get_mut().flush().await?;
    }
    Ok(())
}

/// Runs a full local end-to-end verification of PoC #1:
/// Thunderbird Client ID + PKCE S256 + Loopback callback + Token exchange/refresh + TLS IMAP XOAUTH2
/// (including error continuation decoding on a deliberately bad token).
pub async fn run_m365_oauth_xoauth2_self_test() -> Result<SelfTestReport> {
    use base64::engine::general_purpose::URL_SAFE_NO_PAD;
    use tokio::io::AsyncReadExt;

    let (server_tls, client_tls) = build_ephemeral_tls_pair()?;
    let expected_email = "student@connect.ust.hk".to_string();
    let expected_access_token = "mock-m365-access-token-xyz".to_string();
    let expected_refresh_token = "mock-m365-refresh-token-abc".to_string();
    let expected_code = "mock-auth-code-001".to_string();

    // 1. Bind loopback callback listener simulating external browser redirect.
    let cb_listener = TcpListener::bind("127.0.0.1:0").await?;
    let cb_port = cb_listener.local_addr()?.port();
    let redirect_uri = format!("http://localhost:{cb_port}");

    // 2. Generate PKCE verifier/challenge and authorization URL using Thunderbird Client ID.
    let state = Uuid::new_v4().to_string();
    let verifier = generate_pkce_verifier();
    let challenge = compute_pkce_s256_challenge(&verifier);

    // 3. Spin up local mock OAuth2 token endpoint verifying PKCE code_verifier & client_id.
    let oauth_listener = TcpListener::bind("127.0.0.1:0").await?;
    let oauth_addr = oauth_listener.local_addr()?;
    let expected_challenge = challenge.clone();
    let exp_code_srv = expected_code.clone();
    let exp_tok_srv = expected_access_token.clone();
    let exp_ref_srv = expected_refresh_token.clone();

    let oauth_task = tokio::spawn(async move {
        for expected_grant in ["authorization_code", "refresh_token"] {
            let (mut sock, _) = oauth_listener.accept().await?;
            let mut buf = vec![0u8; 8192];
            let n = sock.read(&mut buf).await?;
            let req = String::from_utf8_lossy(&buf[..n]);
            let body_str = req.split("\r\n\r\n").nth(1).unwrap_or("");
            let form: HashMap<String, String> = form_urlencoded::parse(body_str.as_bytes())
                .into_owned()
                .collect();

            assert_eq!(form.get("client_id").map(String::as_str), Some(THUNDERBIRD_CLIENT_ID));
            assert_eq!(form.get("grant_type").map(String::as_str), Some(expected_grant));

            if expected_grant == "authorization_code" {
                assert_eq!(form.get("code").map(String::as_str), Some(exp_code_srv.as_str()));
                let received_verifier = form.get("code_verifier").cloned().unwrap_or_default();
                let computed = URL_SAFE_NO_PAD.encode(Sha256::digest(received_verifier.as_bytes()));
                assert_eq!(computed, expected_challenge, "PKCE S256 mismatch");
            } else {
                assert_eq!(
                    form.get("refresh_token").map(String::as_str),
                    Some(exp_ref_srv.as_str())
                );
            }

            let resp_json = serde_json::json!({
                "token_type": "Bearer",
                "scope": "https://outlook.office.com/IMAP.AccessAsUser.All offline_access",
                "expires_in": 3600,
                "access_token": exp_tok_srv,
                "refresh_token": exp_ref_srv,
            })
            .to_string();
            let http_resp = format!(
                "HTTP/1.1 200 OK\r\nContent-Type: application/json\r\nContent-Length: {}\r\nConnection: close\r\n\r\n{resp_json}",
                resp_json.len()
            );
            sock.write_all(http_resp.as_bytes()).await?;
            sock.flush().await?;
        }
        Ok::<(), anyhow::Error>(())
    });

    let cfg = M365OAuthConfig {
        authority_base_url: format!("http://{oauth_addr}"),
        redirect_uri: redirect_uri.clone(),
        ..M365OAuthConfig::default()
    };
    let auth_url = build_authorization_url(&cfg, &redirect_uri, &state, &challenge, Some(&expected_email))?;
    assert!(auth_url.contains(THUNDERBIRD_CLIENT_ID));
    assert!(auth_url.contains("code_challenge_method=S256"));

    // 4. Simulate browser redirecting back to the loopback listener with code + state.
    let state_cb = state.clone();
    let code_cb = expected_code.clone();
    let cb_hit_task = tokio::spawn(async move {
        let mut s = tokio::net::TcpStream::connect(("127.0.0.1", cb_port)).await?;
        let get = format!("GET /?code={code_cb}&state={state_cb} HTTP/1.1\r\nHost: localhost\r\n\r\n");
        s.write_all(get.as_bytes()).await?;
        s.flush().await?;
        let mut resp = Vec::new();
        let _ = s.read_to_end(&mut resp).await;
        Ok::<(), anyhow::Error>(())
    });
    let received_code = await_loopback_callback(cb_listener, &state, 5).await?;
    cb_hit_task.await??;
    assert_eq!(received_code, expected_code);

    // 5. Exchange code for tokens and exercise refresh_token grant.
    let http = reqwest::Client::new();
    let token_resp = exchange_authorization_code(&http, &cfg, &redirect_uri, &received_code, &verifier).await?;
    let refreshed = refresh_access_token(&http, &cfg, token_resp.refresh_token.as_deref().unwrap()).await?;
    oauth_task.await??;

    // 6. Spin up TLS IMAP server supporting XOAUTH2 (test bad token diagnostic + valid login).
    let imap_listener = TcpListener::bind("127.0.0.1:0").await?;
    let imap_port = imap_listener.local_addr()?.port();
    let acceptor = TlsAcceptor::from(server_tls);
    let email_srv = expected_email.clone();
    let tok_srv = expected_access_token.clone();

    let imap_srv = tokio::spawn(async move {
        for _ in 0..2 {
            let (tcp, _) = imap_listener.accept().await?;
            let tls = acceptor.accept(tcp).await?;
            handle_mock_imap_session(tls, Some((email_srv.clone(), tok_srv.clone())), None).await?;
        }
        Ok::<(), anyhow::Error>(())
    });

    let imap_cfg = ImapConfig {
        host: "localhost".into(),
        port: imap_port,
        tls_mode: ImapTlsMode::ImplicitTls,
        send_client_id: false,
    };

    // Negative check: invalid token must cleanly decode `+ <base64-json-error>` challenge.
    let mut bad_client = ImapClient::connect_with_tls_config(&imap_cfg, client_tls.clone()).await?;
    let bad_err = bad_client
        .authenticate_xoauth2(&expected_email, "wrong-token")
        .await
        .expect_err("wrong token must fail");
    let bad_err_msg = bad_err.to_string();
    assert!(
        bad_err_msg.contains("xoauth2 detail") && bad_err_msg.contains("401"),
        "unexpected xoauth2 error message: {bad_err_msg}"
    );
    let _ = bad_client.logout().await;

    // Positive check: valid refreshed token authenticates and fetches headers read-only.
    let mut client = ImapClient::connect_with_tls_config(&imap_cfg, client_tls).await?;
    let caps = client.capabilities().await?;
    assert!(caps.iter().any(|c| c == "AUTH=XOAUTH2"));
    client
        .authenticate_xoauth2(&expected_email, &refreshed.access_token)
        .await?;
    let summary = client.examine_mailbox("INBOX").await?;
    let uids = client.uid_search_all().await?;
    let headers = client.uid_fetch_headers(&uids).await?;
    client.logout().await?;
    imap_srv.await??;

    if headers.len() != 2 {
        bail!("expected 2 headers, got {}", headers.len());
    }

    Ok(SelfTestReport {
        name: "PoC #1 — M365 OAuth2 (Thunderbird Client ID + PKCE S256) & TLS IMAP XOAUTH2".into(),
        details: vec![
            format!("client_id={THUNDERBIRD_CLIENT_ID} (PKCE S256 + CSRF state verified)"),
            format!("loopback_callback={redirect_uri} -> authorization_code + refresh_token OK"),
            format!("xoauth2_bad_token_error_decoded=true"),
            format!("mailbox={} exists={} fetched_headers={}", summary.mailbox, summary.exists, headers.len()),
        ],
    })
}

/// Runs a full local end-to-end verification of PoC #2: Generic IMAP LOGIN over Implicit TLS & STARTTLS.
pub async fn run_generic_imap_self_test() -> Result<SelfTestReport> {
    let (server_tls, client_tls) = build_ephemeral_tls_pair()?;
    let user = "user@example.edu".to_string();
    let pass = "app-pass-\"quoted\"\\test".to_string();

    // 1. Implicit TLS test
    let tls_listener = TcpListener::bind("127.0.0.1:0").await?;
    let tls_port = tls_listener.local_addr()?.port();
    let acceptor = TlsAcceptor::from(server_tls.clone());
    let u1 = user.clone();
    let p1 = r#"app-pass-\"quoted\"\\test"#.to_string();
    let srv_tls = tokio::spawn(async move {
        let (tcp, _) = tls_listener.accept().await?;
        let tls = acceptor.accept(tcp).await?;
        handle_mock_imap_session(tls, None, Some((u1, p1))).await
    });

    let cfg_tls = ImapConfig {
        host: "localhost".into(),
        port: tls_port,
        tls_mode: ImapTlsMode::ImplicitTls,
        send_client_id: true,
    };
    let mut client = ImapClient::connect_with_tls_config(&cfg_tls, client_tls.clone()).await?;
    client.send_client_id("Scheduler", "0.1.0").await?;
    client.login(&user, &pass).await?;
    let summary = client.examine_mailbox("INBOX").await?;
    let uids = client.uid_search_all().await?;
    let headers = client.uid_fetch_headers(&uids).await?;
    client.logout().await?;
    srv_tls.await??;
    if headers.len() != 2 {
        bail!("expected 2 headers in generic IMAP test, got {}", headers.len());
    }

    // 2. STARTTLS upgrade test
    let st_listener = TcpListener::bind("127.0.0.1:0").await?;
    let st_port = st_listener.local_addr()?.port();
    let st_acceptor = TlsAcceptor::from(server_tls);
    let u2 = user.clone();
    let p2 = r#"app-pass-\"quoted\"\\test"#.to_string();
    let srv_st = tokio::spawn(async move {
        let (tcp, _) = st_listener.accept().await?;
        let mut plain = BufReader::new(tcp);
        plain.get_mut().write_all(b"* OK Ready for STARTTLS\r\n").await?;
        plain.get_mut().flush().await?;
        let mut cmd = String::new();
        plain.read_line(&mut cmd).await?;
        assert!(cmd.contains("STARTTLS"));
        plain.get_mut().write_all(b"A0001 OK Begin TLS negotiation\r\n").await?;
        plain.get_mut().flush().await?;
        let tls = st_acceptor.accept(plain.into_inner()).await?;
        handle_mock_imap_session(tls, None, Some((u2, p2))).await
    });

    let cfg_st = ImapConfig {
        host: "localhost".into(),
        port: st_port,
        tls_mode: ImapTlsMode::StartTls,
        send_client_id: false,
    };
    let mut st_client = ImapClient::connect_with_tls_config(&cfg_st, client_tls).await?;
    st_client.login(&user, &pass).await?;
    let st_summary = st_client.examine_mailbox("INBOX").await?;
    st_client.logout().await?;
    srv_st.await??;

    Ok(SelfTestReport {
        name: "PoC #2 — Generic IMAP (Implicit TLS + RFC 2971 ID + STARTTLS)".into(),
        details: vec![
            format!("implicit_tls_mailbox={} exists={} headers={}", summary.mailbox, summary.exists, headers.len()),
            format!("escaped_password_login=OK (quotes & backslashes properly escaped)"),
            format!("starttls_upgrade_mailbox={} exists={}", st_summary.mailbox, st_summary.exists),
        ],
    })
}
