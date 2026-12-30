use std::sync::Arc;
use std::time::Duration;

use base64::engine::general_purpose::STANDARD;
use base64::Engine;
use chrono::Datelike;
use rustls::pki_types::ServerName;
use rustls::ClientConfig;
use serde::{Deserialize, Serialize};
use thiserror::Error;
use tokio::io::{AsyncBufRead, AsyncBufReadExt, AsyncReadExt, AsyncWrite, AsyncWriteExt, BufReader};
use tokio::net::TcpStream;
use tokio_rustls::TlsConnector;

const IMAP_CONNECT_TIMEOUT: Duration = Duration::from_secs(20);
const IMAP_TLS_TIMEOUT: Duration = Duration::from_secs(20);
const IMAP_IO_TIMEOUT: Duration = Duration::from_secs(30);
const IMAP_BODY_TIMEOUT: Duration = Duration::from_secs(60);
pub(crate) const IMAP_FETCH_CHUNK_SIZE: usize = 5;

#[derive(Debug, Error)]
pub enum ImapError {
    #[error("io error: {0}")]
    Io(#[from] std::io::Error),
    #[error("invalid server name: {0}")]
    InvalidServerName(String),
    #[error("tls handshake failed: {0}")]
    Tls(String),
    #[error("imap operation timed out during {0}")]
    Timeout(String),
    #[error("imap server rejected command '{command}': {response}")]
    ServerRejected { command: String, response: String },
    #[error("imap protocol error: {0}")]
    Protocol(String),
    #[error("server closed connection unexpectedly")]
    UnexpectedEof,
}

#[derive(Debug, Clone, Copy, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "SCREAMING_SNAKE_CASE")]
pub enum ImapTlsMode {
    ImplicitTls,
    StartTls,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct ImapConfig {
    pub host: String,
    pub port: u16,
    pub tls_mode: ImapTlsMode,
    pub send_client_id: bool,
}

#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
pub struct MailboxSummary {
    pub mailbox: String,
    pub exists: usize,
}

#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
pub struct ImapMessageHeader {
    pub uid: u32,
    pub subject: Option<String>,
    pub from: Option<String>,
    pub date: Option<String>,
}

#[derive(Debug, Clone, PartialEq, Eq)]
pub struct ImapRawMessage {
    pub uid: u32,
    pub rfc822_bytes: Vec<u8>,
    pub received: Option<chrono::DateTime<chrono::FixedOffset>>,
}

/// Encodes RFC 7628 SASL XOAUTH2 initial response payload in Base64.
pub fn encode_xoauth2_sasl(email: &str, access_token: &str) -> String {
    let raw = format!("user={email}\x01auth=Bearer {access_token}\x01\x01");
    STANDARD.encode(raw.as_bytes())
}

/// Quotes an IMAP string per RFC 3501 (escaping `\` and `"`).
pub fn quote_imap_string(value: &str) -> String {
    let mut out = String::with_capacity(value.len() + 2);
    out.push('"');
    for ch in value.chars() {
        if ch == '\\' || ch == '"' {
            out.push('\\');
        }
        out.push(ch);
    }
    out.push('"');
    out
}

pub fn default_webpki_client_config() -> Arc<ClientConfig> {
    let mut root_store = rustls::RootCertStore::empty();
    root_store.extend(webpki_roots::TLS_SERVER_ROOTS.iter().cloned());
    // Intentionally use the pure-Rust `ring` crypto provider for cross-platform compatibility.
    #[allow(deprecated)]
    let provider = Arc::new(rustls::crypto::ring::default_provider());
    let config = ClientConfig::builder_with_provider(provider)
        .with_safe_default_protocol_versions()
        .expect("default TLS protocol versions")
        .with_root_certificates(root_store)
        .with_no_client_auth();
    Arc::new(config)
}

trait AsyncReadWrite: AsyncBufRead + AsyncWrite + Unpin + Send {}
impl<T: AsyncBufRead + AsyncWrite + Unpin + Send> AsyncReadWrite for T {}

pub struct ImapClient {
    stream: Box<dyn AsyncReadWrite>,
    tag_counter: u32,
    pub greeting: String,
}

impl ImapClient {
    pub async fn connect(config: &ImapConfig) -> Result<Self, ImapError> {
        Self::connect_with_tls_config(config, default_webpki_client_config()).await
    }

    pub async fn connect_with_tls_config(
        config: &ImapConfig,
        tls_config: Arc<ClientConfig>,
    ) -> Result<Self, ImapError> {
        let addr = format!("{}:{}", config.host, config.port);
        let tcp = tokio::time::timeout(IMAP_CONNECT_TIMEOUT, TcpStream::connect(&addr))
            .await
            .map_err(|_| ImapError::Timeout(format!("TCP connect to {addr}")))??;
        let server_name = ServerName::try_from(config.host.clone())
            .map_err(|_| ImapError::InvalidServerName(config.host.clone()))?;

        match config.tls_mode {
            ImapTlsMode::ImplicitTls => {
                let connector = TlsConnector::from(tls_config);
                let tls = tokio::time::timeout(IMAP_TLS_TIMEOUT, connector.connect(server_name, tcp))
                    .await
                    .map_err(|_| ImapError::Timeout("TLS handshake".into()))?
                    .map_err(|e| ImapError::Tls(e.to_string()))?;
                let mut reader = BufReader::new(tls);
                let greeting = read_line_with_timeout(&mut reader, "server greeting").await?;
                Ok(Self {
                    stream: Box::new(reader),
                    tag_counter: 1,
                    greeting: greeting.trim().to_string(),
                })
            }
            ImapTlsMode::StartTls => {
                let mut plain = BufReader::new(tcp);
                let greeting = read_line_with_timeout(&mut plain, "server greeting").await?;
                tokio::time::timeout(IMAP_IO_TIMEOUT, async {
                    plain.get_mut().write_all(b"A0001 STARTTLS\r\n").await?;
                    plain.get_mut().flush().await
                })
                .await
                .map_err(|_| ImapError::Timeout("STARTTLS write".into()))??;
                loop {
                    let line = read_line_with_timeout(&mut plain, "STARTTLS response").await?;
                    if line.starts_with("A0001 ") {
                        if !line.starts_with("A0001 OK") {
                            return Err(ImapError::ServerRejected {
                                command: "STARTTLS".into(),
                                response: line.trim().to_string(),
                            });
                        }
                        break;
                    }
                }
                let tcp = plain.into_inner();
                let connector = TlsConnector::from(tls_config);
                let tls = tokio::time::timeout(IMAP_TLS_TIMEOUT, connector.connect(server_name, tcp))
                    .await
                    .map_err(|_| ImapError::Timeout("STARTTLS TLS handshake".into()))?
                    .map_err(|e| ImapError::Tls(e.to_string()))?;
                Ok(Self {
                    stream: Box::new(BufReader::new(tls)),
                    tag_counter: 2,
                    greeting: greeting.trim().to_string(),
                })
            }
        }
    }

    fn next_tag(&mut self) -> String {
        let tag = format!("A{:04}", self.tag_counter);
        self.tag_counter += 1;
        tag
    }

    async fn read_line_strict(&mut self) -> Result<String, ImapError> {
        read_line_with_timeout(&mut self.stream, "IMAP read").await
    }

    async fn send_raw(&mut self, data: &str) -> Result<(), ImapError> {
        tokio::time::timeout(IMAP_IO_TIMEOUT, async {
            self.stream.write_all(data.as_bytes()).await?;
            self.stream.flush().await
        })
        .await
        .map_err(|_| ImapError::Timeout("IMAP write".into()))??;
        Ok(())
    }

    async fn run_command(&mut self, cmd_name: &str, args: &str) -> Result<Vec<String>, ImapError> {
        let tag = self.next_tag();
        let line = if args.is_empty() {
            format!("{tag} {cmd_name}\r\n")
        } else {
            format!("{tag} {cmd_name} {args}\r\n")
        };
        self.send_raw(&line).await?;

        let mut untagged = Vec::new();
        loop {
            let resp = self.read_line_strict().await?;
            let trimmed = resp.trim_end_matches(&['\r', '\n'][..]);
            if let Some(rest) = trimmed.strip_prefix(&format!("{tag} ")) {
                if rest.starts_with("OK") {
                    return Ok(untagged);
                }
                return Err(ImapError::ServerRejected {
                    command: cmd_name.to_string(),
                    response: rest.to_string(),
                });
            }
            untagged.push(trimmed.to_string());
        }
    }

    pub async fn capabilities(&mut self) -> Result<Vec<String>, ImapError> {
        let lines = self.run_command("CAPABILITY", "").await?;
        let mut caps = Vec::new();
        for line in lines {
            if let Some(rest) = line.strip_prefix("* CAPABILITY ") {
                caps.extend(rest.split_whitespace().map(str::to_string));
            }
        }
        Ok(caps)
    }

    /// Authenticates via SASL XOAUTH2 (Microsoft 365). Properly handles `+ <base64-json-error>`
    /// continuation challenges by replying with `\r\n` and surfacing the decoded server error.
    pub async fn authenticate_xoauth2(
        &mut self,
        email: &str,
        access_token: &str,
    ) -> Result<(), ImapError> {
        let tag = self.next_tag();
        let payload = encode_xoauth2_sasl(email, access_token);
        self.send_raw(&format!("{tag} AUTHENTICATE XOAUTH2 {payload}\r\n"))
            .await?;

        let mut challenge_detail: Option<String> = None;
        loop {
            let resp = self.read_line_strict().await?;
            let trimmed = resp.trim_end_matches(&['\r', '\n'][..]);
            if let Some(cont) = trimmed.strip_prefix("+ ") {
                let decoded = STANDARD
                    .decode(cont.trim())
                    .ok()
                    .and_then(|b| String::from_utf8(b).ok())
                    .unwrap_or_else(|| cont.trim().to_string());
                challenge_detail = Some(decoded);
                self.send_raw("\r\n").await?;
                continue;
            }
            if let Some(rest) = trimmed.strip_prefix(&format!("{tag} ")) {
                if rest.starts_with("OK") {
                    return Ok(());
                }
                let msg = match challenge_detail {
                    Some(detail) => format!("{rest} (xoauth2 detail: {detail})"),
                    None => rest.to_string(),
                };
                return Err(ImapError::ServerRejected {
                    command: "AUTHENTICATE XOAUTH2".into(),
                    response: msg,
                });
            }
        }
    }

    pub async fn login(&mut self, username: &str, password: &str) -> Result<(), ImapError> {
        let args = format!(
            "{} {}",
            quote_imap_string(username),
            quote_imap_string(password)
        );
        self.run_command("LOGIN", &args).await?;
        Ok(())
    }

    /// Sends optional RFC 2971 IMAP ID (required by providers such as 163/Coremail).
    pub async fn send_client_id(&mut self, name: &str, version: &str) -> Result<(), ImapError> {
        let args = format!(
            "(\"name\" {} \"version\" {})",
            quote_imap_string(name),
            quote_imap_string(version)
        );
        let _ = self.run_command("ID", &args).await?;
        Ok(())
    }

    /// Selects a mailbox in READ-ONLY mode (`EXAMINE`) so PoC checks never alter `\Seen` flags.
    pub async fn examine_mailbox(&mut self, mailbox: &str) -> Result<MailboxSummary, ImapError> {
        let lines = self
            .run_command("EXAMINE", &quote_imap_string(mailbox))
            .await?;
        let mut exists = 0usize;
        for line in lines {
            let parts: Vec<&str> = line.split_whitespace().collect();
            if parts.len() == 3 && parts[0] == "*" && parts[2].eq_ignore_ascii_case("EXISTS") {
                exists = parts[1].parse().unwrap_or(0);
            }
        }
        Ok(MailboxSummary {
            mailbox: mailbox.to_string(),
            exists,
        })
    }

    pub async fn uid_search_all(&mut self) -> Result<Vec<u32>, ImapError> {
        let lines = self.run_command("UID SEARCH", "ALL").await?;
        let mut uids = Vec::new();
        for line in lines {
            if let Some(rest) = line.strip_prefix("* SEARCH") {
                for tok in rest.split_whitespace() {
                    if let Ok(uid) = tok.parse::<u32>() {
                        uids.push(uid);
                    }
                }
            }
        }
        Ok(uids)
    }

    pub async fn uid_fetch_headers(&mut self, uids: &[u32]) -> Result<Vec<ImapMessageHeader>, ImapError> {
        if uids.is_empty() {
            return Ok(Vec::new());
        }
        let seq = uids
            .iter()
            .map(u32::to_string)
            .collect::<Vec<_>>()
            .join(",");
        let tag = self.next_tag();
        self.send_raw(&format!(
            "{tag} UID FETCH {seq} (UID BODY.PEEK[HEADER.FIELDS (SUBJECT FROM DATE)])\r\n"
        ))
        .await?;

        let mut headers = Vec::new();
        let mut current_uid: Option<u32> = None;
        let mut in_header_block = false;
        let mut subject: Option<String> = None;
        let mut from: Option<String> = None;
        let mut date: Option<String> = None;

        loop {
            let resp = self.read_line_strict().await?;
            let trimmed = resp.trim_end_matches(&['\r', '\n'][..]);
            if let Some(rest) = trimmed.strip_prefix(&format!("{tag} ")) {
                if rest.starts_with("OK") {
                    break;
                }
                return Err(ImapError::ServerRejected {
                    command: "UID FETCH".into(),
                    response: rest.to_string(),
                });
            }
            if trimmed.starts_with("* ") && trimmed.contains("FETCH") {
                current_uid = extract_uid_from_fetch(trimmed);
                subject = None;
                from = None;
                date = None;
                in_header_block = true;
                continue;
            }
            if in_header_block {
                if trimmed == ")" {
                    if let Some(uid) = current_uid.take() {
                        headers.push(ImapMessageHeader {
                            uid,
                            subject: subject.take(),
                            from: from.take(),
                            date: date.take(),
                        });
                    }
                    in_header_block = false;
                    continue;
                }
                if let Some((k, v)) = trimmed.split_once(':') {
                    match k.trim().to_ascii_lowercase().as_str() {
                        "subject" => subject = Some(v.trim().to_string()),
                        "from" => from = Some(v.trim().to_string()),
                        "date" => date = Some(v.trim().to_string()),
                        _ => {}
                    }
                }
            }
        }
        Ok(headers)
    }

    pub async fn uid_search_since(&mut self, since: chrono::NaiveDate) -> Result<Vec<u32>, ImapError> {
        let criteria = format!("SINCE {}", format_imap_since_date(since));
        let lines = self.run_command("UID SEARCH", &criteria).await?;
        let mut uids = Vec::new();
        for line in lines {
            if let Some(rest) = line.strip_prefix("* SEARCH") {
                for tok in rest.split_whitespace() {
                    if let Ok(uid) = tok.parse::<u32>() {
                        uids.push(uid);
                    }
                }
            }
        }
        uids.sort_unstable();
        Ok(uids)
    }

    pub async fn uid_search_newer_than(&mut self, last_uid: u32) -> Result<Vec<u32>, ImapError> {
        let criteria = if last_uid == 0 {
            "ALL".to_string()
        } else {
            format!("UID {}:*", last_uid.saturating_add(1))
        };
        let lines = self.run_command("UID SEARCH", &criteria).await?;
        let mut uids = Vec::new();
        for line in lines {
            if let Some(rest) = line.strip_prefix("* SEARCH") {
                for tok in rest.split_whitespace() {
                    if let Ok(uid) = tok.parse::<u32>() {
                        if uid > last_uid {
                            uids.push(uid);
                        }
                    }
                }
            }
        }
        uids.sort_unstable();
        Ok(uids)
    }

    /// Fetches full raw RFC 822 bytes in small chunks using exact IMAP `{byte_len}\r\n` literal reads.
    /// Also extracts `UID` from the trailing FETCH line when servers such as Exchange Online emit
    /// `UID` after the body literal (`* 1 FETCH (BODY[] {N}\r\n<bytes> UID 42)\r\n`).
    pub async fn uid_fetch_rfc822(&mut self, uids: &[u32]) -> Result<Vec<ImapRawMessage>, ImapError> {
        if uids.is_empty() {
            return Ok(Vec::new());
        }
        let mut messages = Vec::new();
        for chunk in uids.chunks(IMAP_FETCH_CHUNK_SIZE) {
            let chunk_msgs = self.uid_fetch_rfc822_chunk(chunk).await?;
            messages.extend(chunk_msgs);
        }
        Ok(messages)
    }

    async fn uid_fetch_rfc822_chunk(&mut self, uids: &[u32]) -> Result<Vec<ImapRawMessage>, ImapError> {
        let seq = uids
            .iter()
            .map(u32::to_string)
            .collect::<Vec<_>>()
            .join(",");
        let tag = self.next_tag();
        self.send_raw(&format!("{tag} UID FETCH {seq} (UID INTERNALDATE BODY.PEEK[])\r\n"))
            .await?;

        let mut messages = Vec::new();
        loop {
            let line = self.read_line_strict().await?;
            let trimmed = line.trim_end_matches(&['\r', '\n'][..]);
            if let Some(rest) = trimmed.strip_prefix(&format!("{tag} ")) {
                if rest.starts_with("OK") {
                    break;
                }
                return Err(ImapError::ServerRejected {
                    command: "UID FETCH RFC822".into(),
                    response: rest.to_string(),
                });
            }
            if trimmed.starts_with("* ") && trimmed.contains("FETCH") {
                let mut uid = extract_uid_from_fetch(trimmed);
                let mut received = internal_date(trimmed);
                if let Some(lit_len) = extract_literal_length(trimmed) {
                    let mut buf = vec![0u8; lit_len];
                    tokio::time::timeout(IMAP_BODY_TIMEOUT, self.stream.read_exact(&mut buf))
                        .await
                        .map_err(|_| ImapError::Timeout(format!("UID FETCH body ({lit_len} bytes)")))??;

                    // Consume trailing FETCH metadata line(s) until closing `)` and capture UID if trailing.
                    loop {
                        let tail = self.read_line_strict().await?;
                        let tail_trimmed = tail.trim_end_matches(&['\r', '\n'][..]);
                        if uid.is_none() {
                            uid = extract_uid_from_fetch(tail_trimmed);
                        }
                        received = received.or_else(|| internal_date(tail_trimmed));
                        if tail_trimmed.ends_with(')') {
                            break;
                        }
                    }

                    messages.push(ImapRawMessage {
                        uid: uid.filter(|u| uids.contains(u)).ok_or_else(||
                            ImapError::Protocol("Missing or unexpected UID in FETCH".into()))?,
                        received,
                        rfc822_bytes: buf,
                    });
                }
            }
        }
        Ok(messages)
    }

    pub async fn logout(mut self) -> Result<(), ImapError> {
        let _ = self.run_command("LOGOUT", "").await;
        Ok(())
    }
}

// SINCE uses the server's calendar date, regardless of its time-zone offset.
fn internal_date(line: &str) -> Option<chrono::DateTime<chrono::FixedOffset>> {
    let index = line.to_ascii_uppercase().find("INTERNALDATE ")?;
    let raw = line[index..].split('"').nth(1)?.trim();
    chrono::DateTime::parse_from_str(raw, "%d-%b-%Y %H:%M:%S %z").ok()
}

/// Formats an RFC 3501 IMAP date (`dd-Mon-yyyy`) using invariant English month abbreviations.
pub fn format_imap_since_date(date: chrono::NaiveDate) -> String {
    const MONTHS: [&str; 12] = [
        "Jan", "Feb", "Mar", "Apr", "May", "Jun",
        "Jul", "Aug", "Sep", "Oct", "Nov", "Dec",
    ];
    let month = MONTHS[(date.month() - 1) as usize];
    format!("{:02}-{month}-{:04}", date.day(), date.year())
}

async fn read_line_with_timeout<R: AsyncBufRead + Unpin>(
    reader: &mut R,
    label: &str,
) -> Result<String, ImapError> {
    let mut bytes = Vec::new();
    let n = tokio::time::timeout(IMAP_IO_TIMEOUT, reader.read_until(b'\n', &mut bytes))
        .await
        .map_err(|_| ImapError::Timeout(label.to_string()))??;
    if n == 0 {
        return Err(ImapError::UnexpectedEof);
    }
    Ok(String::from_utf8_lossy(&bytes).into_owned())
}

fn extract_uid_from_fetch(line: &str) -> Option<u32> {
    let parts: Vec<&str> = line.split_whitespace().collect();
    for pair in parts.windows(2) {
        let key = pair[0].trim_start_matches('(');
        if key.eq_ignore_ascii_case("UID") {
            let digits: String = pair[1].chars().take_while(|c| c.is_ascii_digit()).collect();
            if let Ok(uid) = digits.parse::<u32>() {
                return Some(uid);
            }
        }
    }
    None
}

fn extract_literal_length(line: &str) -> Option<usize> {
    let open = line.rfind('{')?;
    let close = line[open..].find('}')?;
    line[open + 1..open + close].parse::<usize>().ok()
}

#[cfg(test)]
mod tests {
    use super::*;
    use tokio::io::{duplex, BufReader};

    #[test]
    fn formats_rfc3501_since_date_in_english() {
        let d = chrono::NaiveDate::from_ymd_opt(2026, 12, 10).unwrap();
        assert_eq!(format_imap_since_date(d), "10-Dec-2026");
        let d2 = chrono::NaiveDate::from_ymd_opt(2026, 1, 5).unwrap();
        assert_eq!(format_imap_since_date(d2), "05-Jan-2026");
    }

    #[tokio::test]
    async fn window_fetches_over_twenty_and_only_missing_on_repeat() {
        let tmp=tempfile::tempdir().unwrap();
        let service=crate::AiMailService::open_in_memory(tmp.path(),Arc::new(crate::InMemorySecretStore::default())).unwrap();
        for expected in [47,0] {
            let (client_io,server_io)=duplex(16384);
            let client=ImapClient{stream:Box::new(BufReader::new(client_io)),tag_counter:1,greeting:"* OK".into()};
            let mock=tokio::spawn(async move {
                let mut server=BufReader::new(server_io);
                let mut fetched=0;
                loop {
                    let mut line=String::new();
                    assert!(server.read_line(&mut line).await.unwrap()>0);
                    let (tag,request)=line.trim_end().split_once(' ').unwrap();
                    let mut reply=String::new();
                    if request.starts_with("EXAMINE ") {
                        reply.push_str("* 47 EXISTS\r\n");
                    } else if request=="UID SEARCH SINCE 05-Jan-2026" {
                        let ids=(1..=47).map(|n|n.to_string()).collect::<Vec<_>>().join(" ");
                        reply.push_str(&format!("* SEARCH {ids}\r\n"));
                    } else if request.starts_with("UID FETCH ") {
                        assert!(request.ends_with("(UID INTERNALDATE BODY.PEEK[])"));
                        let ids=request.split_whitespace().nth(2).unwrap().split(',').collect::<Vec<_>>();
                        assert!(ids.len()<=IMAP_FETCH_CHUNK_SIZE);
                        for uid in ids {
                            fetched+=1;
                            let msg=format!("From: faculty@example.org\r\nSubject: Notice {uid}\r\n\r\nHi");
                            reply.push_str(&format!("* 1 FETCH (UID {uid} INTERNALDATE \"05-Jan-2026 01:00:00 +0800\" BODY[] {{{}}}\r\n{msg})\r\n",msg.len()));
                        }
                    } else {
                        assert_eq!(request,"LOGOUT");
                    }
                    reply.push_str(&format!("{tag} OK finished\r\n"));
                    server.get_mut().write_all(reply.as_bytes()).await.unwrap();
                    if request=="LOGOUT"{break;}
                }
                fetched
            });
            let result=service.receive_window(client,"test","mail",45,
                chrono::NaiveDate::from_ymd_opt(2026,1,5).unwrap()).await.unwrap();
            assert_eq!(mock.await.unwrap(),expected);
            assert_eq!(result.scanned_messages,expected);
            assert_eq!(service.inbox_messages().unwrap().len(),47);
        }
    }

    #[tokio::test]
    async fn uid_fetch_rfc822_parses_trailing_uid_and_chunks() {
        let (client_io, mut server_io) = duplex(16 * 1024);
        let mut client = ImapClient {
            stream: Box::new(BufReader::new(client_io)),
            tag_counter: 1,
            greeting: "* OK mock".into(),
        };

        let server_task = tokio::spawn(async move {
            let mut srv = BufReader::new(&mut server_io);
            // Expect chunk 1 (5 UIDs)
            let mut cmd1 = String::new();
            srv.read_line(&mut cmd1).await.unwrap();
            assert!(cmd1.starts_with("A0001 UID FETCH 1,2,3,4,5 "), "cmd1={cmd1}");
            for uid in 1u32..=5 {
                let body = format!("Subject: Msg {uid}\r\n\r\nHi");
                let resp = format!(
                    "* {uid} FETCH (BODY[] {{{}}}\r\n{body} UID {uid} INTERNALDATE \" 5-Jan-2026 00:03:05 +0800\")\r\n",
                    body.len()
                );
                srv.get_mut().write_all(resp.as_bytes()).await.unwrap();
            }
            srv.get_mut().write_all(b"A0001 OK FETCH completed\r\n").await.unwrap();
            srv.get_mut().flush().await.unwrap();

            // Expect chunk 2 (remaining 2 UIDs)
            let mut cmd2 = String::new();
            srv.read_line(&mut cmd2).await.unwrap();
            assert!(cmd2.starts_with("A0002 UID FETCH 6,7 "), "cmd2={cmd2}");
            for uid in 6u32..=7 {
                let body = format!("Subject: Msg {uid}\r\n\r\nHi");
                let resp = format!(
                    "* {uid} FETCH (UID {uid} INTERNALDATE \"05-Jan-2026 00:03:05 +0800\" BODY[] {{{}}}\r\n{body})\r\n",
                    body.len()
                );
                srv.get_mut().write_all(resp.as_bytes()).await.unwrap();
            }
            srv.get_mut().write_all(b"A0002 OK FETCH completed\r\n").await.unwrap();
            srv.get_mut().flush().await.unwrap();
        });

        let uids = [1u32, 2, 3, 4, 5, 6, 7];
        let msgs = client.uid_fetch_rfc822(&uids).await.unwrap();
        server_task.await.unwrap();

        assert_eq!(msgs.len(), 7);
        for (i, msg) in msgs.iter().enumerate() {
            assert_eq!(msg.uid, (i + 1) as u32);
            assert_eq!(msg.received.unwrap().date_naive().to_string(), "2026-01-05");
            assert!(String::from_utf8_lossy(&msg.rfc822_bytes).contains(&format!("Msg {}", i + 1)));
        }
    }
}
