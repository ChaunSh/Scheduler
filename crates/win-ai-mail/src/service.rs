use std::path::{Path, PathBuf};
use std::sync::{Arc, Mutex};
use std::time::Duration;

use chrono::{DateTime, Utc};
use rusqlite::{params, Connection, OptionalExtension};
use schedule_core::ScheduleRepository;
use serde::{Deserialize, Serialize};
use sync_engine::AuthoritySyncEngine;
use uuid::Uuid;

use crate::audit_log::{
    get_ai_invocation_detail, get_ai_logged_file, init_ai_mail_schema, list_ai_invocations,
    query_system_logs, record_system_log, run_retention_cleanup, AiInvocationRecord,
    AiInvocationSummary, AiLoggedFile, AiMailError, AiSourceKind, CleanupReport, LogLevel,
    SystemLogEntry,
};
use crate::credential_store::SecretStore;
use crate::imap_client::{ImapClient, ImapConfig, ImapTlsMode};
use crate::llm_client::{invoke_audited_json, LlmStructuredRequest};
use crate::llm_presets::{EmailMultimodalPolicy, LlmPresetKind, LlmProviderConfig, RegionEndpoint};
use crate::mail_filter::{FilterDecision, MailPreFilterConfig};
use crate::mime_pipeline::prepare_multimodal_email;
use crate::oauth_m365::{
    refresh_access_token, run_interactive_browser_login, M365OAuthConfig, THUNDERBIRD_CLIENT_ID,
};
use crate::pdf_pipeline::{prepare_calendar_pdf, PdfRasterizer, WinRtPdfRasterizer};
use crate::proposals::{
    calendar_pdf_extraction_json_schema, commit_proposal_to_authority, compute_proposal_conflicts,
    convert_calendar_rule_to_actions, convert_email_item_to_action, email_extraction_json_schema,
    insert_proposal, list_proposals, reject_proposal, AiProposal, LlmCalendarPdfExtractionResponse,
    LlmEmailExtractionResponse, ProposalActionPayload, ProposalStatus,
};

mod inbox;
mod window;
pub use inbox::{InboxMessage, InboxMessageAttachment, InboxMessageContent};

const LLM_SECRET_SERVICE: &str = "Scheduler.Llm.ApiKey";
const MAIL_SECRET_SERVICE: &str = "Scheduler.Mail.Secret";

fn build_http_client() -> reqwest::Client {
    reqwest::Client::builder()
        .connect_timeout(Duration::from_secs(15))
        .timeout(Duration::from_secs(60))
        .build()
        .unwrap_or_else(|_| reqwest::Client::new())
}

#[derive(Debug, Clone, Copy, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "SCREAMING_SNAKE_CASE")]
pub enum MailProviderKind {
    M365OAuth2,
    GenericImap,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct MailAccountInfo {
    pub id: Uuid,
    pub provider_kind: MailProviderKind,
    pub email: String,
    pub host: String,
    pub port: u16,
    pub tls_mode: ImapTlsMode,
    pub send_client_id: bool,
    pub oauth_client_id: Option<String>,
    pub oauth_tenant: Option<String>,
    pub last_uid: u32,
    pub enabled: bool,
    pub created_at: DateTime<Utc>,
}

#[derive(Debug, Clone, Deserialize)]
pub struct CreateMailAccountRequest {
    pub filter: Option<MailPreFilterConfig>,
    pub provider_kind: MailProviderKind,
    pub email: String,
    pub host: String,
    pub port: u16,
    pub tls_mode: ImapTlsMode,
    #[serde(default)]
    pub send_client_id: bool,
    pub oauth_client_id: Option<String>,
    pub oauth_tenant: Option<String>,
    /// Password (Generic IMAP) or Refresh Token (M365 OAuth2) stored ONLY in `SecretStore` (DPAPI).
    pub secret: Option<String>,
}

#[derive(Debug, Clone, Deserialize)]
pub struct M365InteractiveOAuthRequest {
    pub filter: Option<MailPreFilterConfig>,
    pub email: String,
    pub host: Option<String>,
    pub port: Option<u16>,
    pub client_id: Option<String>,
    pub tenant: Option<String>,
    pub redirect_uri: Option<String>,
    #[serde(default)]
    pub send_client_id: bool,
    pub timeout_secs: Option<u64>,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct IngestEmailOutcome {
    pub message_id: String,
    pub is_filtered: bool,
    pub filter_decision: String,
    pub trace_id: Option<Uuid>,
    pub proposals: Vec<AiProposal>,
    pub skipped_tracking_pixels: usize,
    pub attached_file_count: usize,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct SyncMailOutcome {
    pub scanned_messages: usize,
    pub passed_filter: usize,
    pub skipped_filter: usize,
    pub created_proposals: usize,
    pub new_last_uid: u32,
}

#[derive(Debug, Serialize)]
pub struct FilteredMessage {
    pub message_id: String,
    pub account_id: String,
    pub email: Option<String>,
    pub sender: String,
    pub subject: String,
    pub field: String,
    pub matched_rule: String,
    pub processed_at: String,
}

fn ensure_new_address(conn: &Connection, address: &str) -> Result<(), AiMailError> {
    let address = address.trim().to_lowercase();
    let Some((local, domain)) = address.split_once('@') else {
        return Err(AiMailError::Validation("invalid email".into()));
    };
    if local.is_empty() || domain.is_empty() || domain.contains('@') || address.contains(char::is_whitespace) {
        return Err(AiMailError::Validation("invalid email".into()));
    }
    // Compare in Rust so Unicode and whitespace in legacy rows are handled too.
    let mut stmt = conn.prepare("SELECT email FROM mail_accounts")?;
    for row in stmt.query_map([], |r| r.get::<_, String>(0))? {
        if row?.trim().to_lowercase() == address {
            return Err(AiMailError::Validation("duplicate email address".into()));
        }
    }
    Ok(())
}

pub struct AiMailService {
    conn: Mutex<Connection>,
    pub cache_dir: PathBuf,
    secrets: Arc<dyn SecretStore>,
    rasterizer: Arc<dyn PdfRasterizer>,
    http: reqwest::Client,
}

impl AiMailService {
    pub fn open_in_memory(
        cache_dir: impl Into<PathBuf>,
        secrets: Arc<dyn SecretStore>,
    ) -> Result<Self, AiMailError> {
        let conn = Connection::open_in_memory()?;
        init_ai_mail_schema(&conn)?;
        Ok(Self {
            conn: Mutex::new(conn),
            cache_dir: cache_dir.into(),
            secrets,
            rasterizer: Arc::new(WinRtPdfRasterizer),
            http: build_http_client(),
        })
    }

    pub fn open_path(
        db_path: impl AsRef<Path>,
        cache_dir: impl Into<PathBuf>,
        secrets: Arc<dyn SecretStore>,
    ) -> Result<Self, AiMailError> {
        let conn = Connection::open(db_path)?;
        init_ai_mail_schema(&conn)?;
        Ok(Self {
            conn: Mutex::new(conn),
            cache_dir: cache_dir.into(),
            secrets,
            rasterizer: Arc::new(WinRtPdfRasterizer),
            http: build_http_client(),
        })
    }

    pub fn with_rasterizer(mut self, rasterizer: Arc<dyn PdfRasterizer>) -> Self {
        self.rasterizer = rasterizer;
        self
    }

    // ------------------------------------------------------------------
    // Provider config & filter config
    // ------------------------------------------------------------------
    pub fn get_provider_config(&self) -> Result<LlmProviderConfig, AiMailError> {
        let conn = self.conn.lock().map_err(|_| AiMailError::Validation("mutex poisoned".into()))?;
        let raw: Option<String> = conn
            .query_row(
                "SELECT config_json FROM ai_provider_settings WHERE id = 1",
                [],
                |r| r.get(0),
            )
            .optional()?;
        let has_api_key = self
            .secrets
            .get_secret(LLM_SECRET_SERVICE, "default")
            .ok()
            .flatten()
            .is_some_and(|s| !s.trim().is_empty());
        let mut cfg = match raw {
            Some(j) => {
                let mut cfg: LlmProviderConfig = serde_json::from_str(&j)?;
                if cfg.preset != LlmPresetKind::Custom {
                    cfg.supports_native_pdf = matches!(cfg.preset, LlmPresetKind::DeepSeek | LlmPresetKind::Gemini);
                }
                cfg
            }
            None => LlmProviderConfig::from_preset(
                LlmPresetKind::Gemini,
                RegionEndpoint::International,
            ),
        };
        cfg.has_api_key = has_api_key;
        Ok(cfg)
    }

    pub fn set_provider_config(
        &self,
        config: &LlmProviderConfig,
        api_key: Option<&str>,
    ) -> Result<(), AiMailError> {
        config.validate()?;
        if let Some(key) = api_key {
            self.secrets
                .set_secret(LLM_SECRET_SERVICE, "default", key)?;
        }
        let mut stored = config.clone();
        stored.has_api_key = false;
        let conn = self.conn.lock().map_err(|_| AiMailError::Validation("mutex poisoned".into()))?;
        conn.execute(
            r#"
            INSERT INTO ai_provider_settings (id, config_json, updated_at)
            VALUES (1, ?1, ?2)
            ON CONFLICT(id) DO UPDATE SET config_json = excluded.config_json, updated_at = excluded.updated_at
            "#,
            params![serde_json::to_string(&stored)?, Utc::now().to_rfc3339()],
        )?;
        let _ = record_system_log(
            &conn,
            LogLevel::Info,
            "ai_settings",
            &format!("updated LLM provider config: {:?} / {}", config.preset, config.model_id),
            None,
            &[],
            Utc::now(),
        );
        Ok(())
    }

    pub fn get_filter_config(&self) -> Result<MailPreFilterConfig, AiMailError> {
        let conn = self.conn.lock().map_err(|_| AiMailError::Validation("mutex poisoned".into()))?;
        let raw: Option<String> = conn
            .query_row(
                "SELECT config_json FROM mail_filter_rules WHERE id = 1",
                [],
                |r| r.get(0),
            )
            .optional()?;
        match raw {
            Some(j) => Ok(serde_json::from_str(&j)?),
            None => Ok(MailPreFilterConfig::starter_rules()),
        }
    }

    pub fn account_filter(&self, id: Uuid) -> Result<MailPreFilterConfig, AiMailError> {
        let conn = self.conn.lock().map_err(|_| AiMailError::Validation("mutex poisoned".into()))?;
        let json: Option<String> = conn.query_row(
            "SELECT COALESCE(f.config_json, (SELECT config_json FROM mail_filter_rules WHERE id = 1))
             FROM mail_accounts a LEFT JOIN mail_account_filters f ON f.account_id = a.id WHERE a.id = ?1",
            [id.to_string()], |r| r.get(0),
        ).optional()?.ok_or_else(|| AiMailError::NotFound("mail account".into()))?;
        Ok(json.map(|j| serde_json::from_str(&j)).transpose()?.unwrap_or_else(MailPreFilterConfig::starter_rules))
    }

    pub fn set_account_filter(&self, id: Uuid, cfg: &MailPreFilterConfig) -> Result<(), AiMailError> {
        let conn = self.conn.lock().map_err(|_| AiMailError::Validation("mutex poisoned".into()))?;
        let changed = conn.execute(
            "INSERT INTO mail_account_filters (account_id, config_json)
             SELECT id, ?2 FROM mail_accounts WHERE id = ?1
             ON CONFLICT(account_id) DO UPDATE SET config_json = excluded.config_json",
            params![id.to_string(), serde_json::to_string(cfg)?],
        )?;
        if changed == 0 { return Err(AiMailError::NotFound("mail account".into())); }
        Ok(())
    }

    pub fn filtered_messages(&self, offset: i64, limit: i64) -> Result<Vec<FilteredMessage>, AiMailError> {
        let conn = self.conn.lock().map_err(|_| AiMailError::Validation("mutex poisoned".into()))?;
        let mut stmt = conn.prepare(
            "SELECT m.account_id, a.email, m.sender, m.subject,
                    CASE WHEN m.excluded_at IS NOT NULL THEN 'manual' ELSE m.filter_decision END,
                    COALESCE(m.excluded_at,m.processed_at) AS filtered_at, m.message_id
             FROM mail_processed_messages m LEFT JOIN mail_accounts a ON a.id = m.account_id
             WHERE m.is_filtered=1 AND m.expired=0
             ORDER BY filtered_at DESC, m.rowid DESC LIMIT ?1 OFFSET ?2",
        )?;
        let messages = stmt.query_map(params![limit.clamp(1, 200), offset.max(0)], |r| {
            let raw: String = r.get(4)?;
            let (field, matched_rule) = match serde_json::from_str::<FilterDecision>(&raw) {
                Ok(FilterDecision::SkipBlacklisted { field, matched_rule }) => (field, matched_rule),
                // Older builds recorded a debug string instead of structured data.
                _ if raw == "manual" => ("manual".into(), String::new()),
                _ if raw == "SkipNoMatch" => ("legacy_unmatched".into(), String::new()),
                _ => ("legacy".into(), raw),
            };
            Ok(FilteredMessage {
                message_id: r.get(6)?,
                account_id: r.get(0)?, email: r.get(1)?, sender: r.get(2)?, subject: r.get(3)?,
                field, matched_rule, processed_at: r.get(5)?,
            })
        })?.collect::<rusqlite::Result<_>>()?;
        Ok(messages)
    }

    pub fn set_filter_config(&self, config: &MailPreFilterConfig) -> Result<(), AiMailError> {
        let conn = self.conn.lock().map_err(|_| AiMailError::Validation("mutex poisoned".into()))?;
        conn.execute(
            r#"
            INSERT INTO mail_filter_rules (id, config_json, updated_at)
            VALUES (1, ?1, ?2)
            ON CONFLICT(id) DO UPDATE SET config_json = excluded.config_json, updated_at = excluded.updated_at
            "#,
            params![serde_json::to_string(config)?, Utc::now().to_rfc3339()],
        )?;
        Ok(())
    }

    // ------------------------------------------------------------------
    // Mail accounts (secrets strictly in DPAPI SecretStore)
    // ------------------------------------------------------------------
    pub fn add_mail_account(
        &self,
        req: &CreateMailAccountRequest,
        now: DateTime<Utc>,
    ) -> Result<MailAccountInfo, AiMailError> {
        let id = Uuid::now_v7();
        let mut db = self.conn.lock().map_err(|_| AiMailError::Validation("mutex poisoned".into()))?;
        let conn = db.transaction_with_behavior(rusqlite::TransactionBehavior::Immediate)?;
        ensure_new_address(&conn, &req.email)?;
        let pk_s = match req.provider_kind {
            MailProviderKind::M365OAuth2 => "M365_OAUTH2",
            MailProviderKind::GenericImap => "GENERIC_IMAP",
        };
        let tls_s = match req.tls_mode {
            ImapTlsMode::ImplicitTls => "IMPLICIT_TLS",
            ImapTlsMode::StartTls => "STARTTLS",
        };
        conn.execute(
            r#"
            INSERT INTO mail_accounts (
                id, provider_kind, email, host, port, tls_mode, send_client_id,
                oauth_client_id, oauth_tenant, last_uid, enabled, created_at
            ) VALUES (?1, ?2, ?3, ?4, ?5, ?6, ?7, ?8, ?9, 0, 1, ?10)
            "#,
            params![
                id.to_string(),
                pk_s,
                req.email.trim(),
                req.host,
                req.port as i64,
                tls_s,
                if req.send_client_id { 1i64 } else { 0i64 },
                req.oauth_client_id,
                req.oauth_tenant,
                now.to_rfc3339(),
            ],
        )?;
        if let Some(cfg) = &req.filter {
            conn.execute(
                "INSERT INTO mail_account_filters (account_id, config_json) VALUES (?1, ?2)",
                params![id.to_string(), serde_json::to_string(cfg)?],
            )?;
        }
        let secret = req.secret.as_deref().filter(|s| !s.is_empty());
        if let Some(value) = secret {
            self.secrets.set_secret(MAIL_SECRET_SERVICE, &id.to_string(), value)?;
        }
        if let Err(err) = conn.commit() {
            if secret.is_some() { let _ = self.secrets.delete_secret(MAIL_SECRET_SERVICE, &id.to_string()); }
            return Err(err.into());
        }
        let _ = record_system_log(
            &db,
            LogLevel::Info,
            "mail_accounts",
            &format!("added mail account {} ({pk_s})", req.email),
            None,
            &[],
            now,
        );
        Ok(MailAccountInfo {
            id,
            provider_kind: req.provider_kind,
            email: req.email.trim().to_string(),
            host: req.host.clone(),
            port: req.port,
            tls_mode: req.tls_mode,
            send_client_id: req.send_client_id,
            oauth_client_id: req.oauth_client_id.clone(),
            oauth_tenant: req.oauth_tenant.clone(),
            last_uid: 0,
            enabled: true,
            created_at: now,
        })
    }

    pub fn list_mail_accounts(&self) -> Result<Vec<MailAccountInfo>, AiMailError> {
        let conn = self.conn.lock().map_err(|_| AiMailError::Validation("mutex poisoned".into()))?;
        let mut stmt = conn.prepare(
            "SELECT id, provider_kind, email, host, port, tls_mode, send_client_id, oauth_client_id, oauth_tenant, last_uid, enabled, created_at FROM mail_accounts ORDER BY created_at DESC",
        )?;
        let rows = stmt
            .query_map([], |r| {
                Ok((
                    r.get::<_, String>(0)?,
                    r.get::<_, String>(1)?,
                    r.get::<_, String>(2)?,
                    r.get::<_, String>(3)?,
                    r.get::<_, i64>(4)?,
                    r.get::<_, String>(5)?,
                    r.get::<_, i64>(6)? != 0,
                    r.get::<_, Option<String>>(7)?,
                    r.get::<_, Option<String>>(8)?,
                    r.get::<_, i64>(9)?,
                    r.get::<_, i64>(10)? != 0,
                    r.get::<_, String>(11)?,
                ))
            })?
            .collect::<rusqlite::Result<Vec<_>>>()?;

        let mut out = Vec::new();
        for (id_s, pk_s, email, host, port, tls_s, sid, cid, ten, last_uid, en, ca_s) in rows {
            out.push(MailAccountInfo {
                id: Uuid::parse_str(&id_s).map_err(|e| AiMailError::Validation(e.to_string()))?,
                provider_kind: if pk_s == "M365_OAUTH2" {
                    MailProviderKind::M365OAuth2
                } else {
                    MailProviderKind::GenericImap
                },
                email,
                host,
                port: port as u16,
                tls_mode: if tls_s == "STARTTLS" {
                    ImapTlsMode::StartTls
                } else {
                    ImapTlsMode::ImplicitTls
                },
                send_client_id: sid,
                oauth_client_id: cid,
                oauth_tenant: ten,
                last_uid: last_uid as u32,
                enabled: en,
                created_at: DateTime::parse_from_rfc3339(&ca_s)
                    .map(|dt| dt.with_timezone(&Utc))
                    .map_err(|e| AiMailError::Validation(e.to_string()))?,
            });
        }
        Ok(out)
    }

    pub async fn connect_m365_oauth_account(
        &self,
        req: &M365InteractiveOAuthRequest,
        now: DateTime<Utc>,
    ) -> Result<MailAccountInfo, AiMailError> {
        {
            let conn = self.conn.lock().map_err(|_| AiMailError::Validation("mutex poisoned".into()))?;
            ensure_new_address(&conn, &req.email)?;
        }
        let client_id = req
            .client_id
            .as_deref()
            .filter(|s| !s.trim().is_empty())
            .unwrap_or(THUNDERBIRD_CLIENT_ID)
            .to_string();
        let tenant = req
            .tenant
            .as_deref()
            .filter(|s| !s.trim().is_empty())
            .unwrap_or("common")
            .to_string();
        let redirect_uri = req
            .redirect_uri
            .as_deref()
            .filter(|s| !s.trim().is_empty())
            .unwrap_or("http://localhost:0")
            .to_string();
        let host = req
            .host
            .as_deref()
            .filter(|s| !s.trim().is_empty())
            .unwrap_or("outlook.office365.com")
            .to_string();
        let port = req.port.unwrap_or(993);
        let timeout_secs = req.timeout_secs.unwrap_or(180).clamp(30, 600);

        let oauth_cfg = M365OAuthConfig {
            client_id: client_id.clone(),
            tenant: tenant.clone(),
            redirect_uri,
            ..M365OAuthConfig::default()
        };

        let token = run_interactive_browser_login(&oauth_cfg, Some(&req.email), timeout_secs).await?;
        let refresh = token
            .refresh_token
            .filter(|s| !s.trim().is_empty())
            .ok_or_else(|| {
                AiMailError::Validation(
                    "M365 OAuth2 token response did not include refresh_token (ensure offline_access scope)"
                        .into(),
                )
            })?;

        self.add_mail_account(
            &CreateMailAccountRequest {
                filter: req.filter.clone(),
                provider_kind: MailProviderKind::M365OAuth2,
                email: req.email.trim().to_string(),
                host,
                port,
                tls_mode: ImapTlsMode::ImplicitTls,
                send_client_id: req.send_client_id,
                oauth_client_id: Some(client_id),
                oauth_tenant: Some(tenant),
                secret: Some(refresh),
            },
            now,
        )
    }

    pub fn delete_mail_account(&self, id: Uuid) -> Result<(), AiMailError> {
        let mut db = self.conn.lock().map_err(|_| AiMailError::Validation("mutex poisoned".into()))?;
        let conn = db.transaction()?;
        conn.execute("DELETE FROM mail_sources WHERE message_id IN
            (SELECT message_id FROM mail_processed_messages WHERE account_id=?)", [id.to_string()])?;
        conn.execute("DELETE FROM mail_account_filters WHERE account_id = ?1", [id.to_string()])?;
        let affected = conn.execute("DELETE FROM mail_accounts WHERE id = ?1", params![id.to_string()])?;
        if affected == 0 {
            return Err(AiMailError::NotFound(format!("mail account {id}")));
        }
        conn.commit()?;
        let _ = self.secrets.delete_secret(MAIL_SECRET_SERVICE, &id.to_string());
        Ok(())
    }

    fn log_mail_sync(&self, level: LogLevel, message: &str) {
        if let Ok(conn) = self.conn.lock() {
            let _ = record_system_log(&conn, level, "mail_sync", message, None, &[], Utc::now());
        }
    }

    /// Receive only. No model, remote images or schedule snapshot are needed.
    pub async fn sync_mail_account(&self, account_id: Uuid, days: u32) -> Result<SyncMailOutcome, AiMailError> {
        let since = window::first_day(chrono::Local::now().date_naive(), days)?;
        let acc = self
            .list_mail_accounts()?
            .into_iter()
            .find(|a| a.id == account_id)
            .ok_or_else(|| AiMailError::NotFound(format!("mail account {account_id}")))?;
        let secret = self
            .secrets
            .get_secret(MAIL_SECRET_SERVICE, &account_id.to_string())?
            .ok_or_else(|| AiMailError::Validation("missing mail account credential in SecretStore".into()))?;

        self.log_mail_sync(
            LogLevel::Info,
            &format!("connecting to {}:{} for {}", acc.host, acc.port, acc.email),
        );
        let mut client = ImapClient::connect(&ImapConfig {
            host: acc.host.clone(),
            port: acc.port,
            tls_mode: acc.tls_mode,
            send_client_id: acc.send_client_id,
        })
        .await?;

        if acc.send_client_id {
            let _ = client.send_client_id("Scheduler", "0.1.0").await;
        }

        match acc.provider_kind {
            MailProviderKind::M365OAuth2 => {
                self.log_mail_sync(LogLevel::Info, &format!("oauth_refresh for {}", acc.email));
                let oauth_cfg = M365OAuthConfig {
                    client_id: acc
                        .oauth_client_id
                        .clone()
                        .unwrap_or_else(|| THUNDERBIRD_CLIENT_ID.to_string()),
                    tenant: acc.oauth_tenant.clone().unwrap_or_else(|| "common".into()),
                    ..M365OAuthConfig::default()
                };
                let tok = refresh_access_token(&self.http, &oauth_cfg, &secret).await?;
                if let Some(new_rt) = tok.refresh_token.as_deref() {
                    let _ = self
                        .secrets
                        .set_secret(MAIL_SECRET_SERVICE, &account_id.to_string(), new_rt);
                }
                self.log_mail_sync(LogLevel::Info, &format!("authenticating XOAUTH2 for {}", acc.email));
                client.authenticate_xoauth2(&acc.email, &tok.access_token).await?;
            }
            MailProviderKind::GenericImap => {
                self.log_mail_sync(LogLevel::Info, &format!("authenticating LOGIN for {}", acc.email));
                client.login(&acc.email, &secret).await?;
            }
        }

        self.receive_window(client, &account_id.to_string(), &acc.email, acc.last_uid, since).await
    }

    // ------------------------------------------------------------------
    // Explicit per-message extraction
    // ------------------------------------------------------------------
    pub async fn send_mail_to_ai(
        &self, id: Uuid, snapshot: &schedule_core::ScheduleSnapshot, retry: bool,
    ) -> Result<IngestEmailOutcome, AiMailError> {
        let now = Utc::now();
        let provider_cfg = self.get_provider_config()?;
        let api_key = self
            .secrets
            .get_secret(LLM_SECRET_SERVICE, "default")?
            .unwrap_or_default();

        if provider_cfg.preset != LlmPresetKind::Custom
            && !provider_cfg.base_url.starts_with("http://127.0.0.1")
            && !provider_cfg.base_url.starts_with("http://localhost")
            && api_key.trim().is_empty()
        {
            return Err(AiMailError::MissingApiKey);
        }

        provider_cfg.validate()?;
        let (_lease, raw_eml, decision_label) = self.claim_message(id, retry)?;
        std::fs::create_dir_all(&self.cache_dir)?;
        let scratch = tempfile::tempdir_in(&self.cache_dir)?;
        let prepared = prepare_multimodal_email(
            &raw_eml, &EmailMultimodalPolicy::default(), scratch.path(), &self.http,
        ).await?;
        drop(raw_eml);
        let rasterizer = self.rasterizer.clone();
        let cache = self.cache_dir.join("mail_pdf");
        let (mut prepared, pdf) = tokio::task::spawn_blocking(move || {
            let pdf = crate::email_pdf::compose(&prepared, rasterizer.as_ref(), &cache)?;
            Ok::<_, AiMailError>((prepared, pdf))
        }).await.map_err(|e| AiMailError::Pdf(e.to_string()))??;
        prepared.attachments.clear();
        drop(scratch);
        let llm_req = LlmStructuredRequest {
            source_kind: AiSourceKind::Email,
            source_ref: format!("{}: {}", prepared.sender, prepared.subject),
            system_prompt: crate::email_pdf::PROMPT.into(),
            user_prompt: "Read all pages of this single email, including appended figures and notices. Return one JSON object.".into(),
            schema_name: "email_schedule_proposals".into(),
            json_schema: email_extraction_json_schema(),
            attachments: vec![pdf],
        };

        let result = invoke_audited_json::<LlmEmailExtractionResponse>(
            &self.http,
            &self.conn,
            &provider_cfg,
            &api_key,
            &llm_req,
        )
        .await?;

        // Rebuild an ephemeral ScheduleRepository synchronously after `.await` so the future stays `Send`.
        let temp_repo = build_repo_from_snapshot(snapshot)?;
        let mut proposals = Vec::new();
        for item in &result.parsed.proposals {
            if item.title.trim().is_empty() || item.evidence_quote.trim().is_empty() {
                return Err(AiMailError::Validation("Missing title or supporting evidence".into()));
            }
            let action = convert_email_item_to_action(item, &temp_repo, now)?;
            let conflicts = compute_proposal_conflicts(&temp_repo, &action)?;
            let proposal = AiProposal {
                id: Uuid::now_v7(),
                trace_id: Some(result.trace_id),
                source_type: AiSourceKind::Email,
                source_ref: prepared.subject.clone(),
                source_sender: Some(prepared.sender.clone()),
                source_summary: result.parsed.summary.clone(),
                pdf_page_number: None,
                evidence_quote: Some(item.evidence_quote.clone()),
                status: ProposalStatus::Pending,
                action,
                conflicts,
                committed_entity_id: None,
                created_at: now,
                reviewed_at: None,
            };
            proposals.push(proposal);
        }
        let mut conn = self.conn.lock().map_err(|_| AiMailError::Validation("mutex poisoned".into()))?;
        let tx = conn.transaction()?;
        // A failed retry must not invalidate a previous successful review.
        inbox::retire_pending(&tx, id)?;
        for proposal in &proposals {
            insert_proposal(&tx, proposal)?;
        }
        tx.execute(
            "UPDATE mail_processed_messages SET trace_id=?, summary=? WHERE message_id=?",
            params![result.trace_id.to_string(), result.parsed.summary, id.to_string()],
        )?;
        tx.commit()?;
        let _ = record_system_log(
            &conn,
            LogLevel::Info,
            "ai_mail",
            &format!(
                "processed email '{}' -> {} pending proposal(s) (trace {})",
                prepared.subject,
                proposals.len(),
                result.trace_id
            ),
            None,
            &[],
            now,
        );

        Ok(IngestEmailOutcome {
            filter_decision: decision_label,
            trace_id: Some(result.trace_id),
            proposals,
            skipped_tracking_pixels: prepared.skipped_tracking_pixels,
            attached_file_count: 1,
            message_id: id.to_string(),
            is_filtered: false,
        })
    }

    pub async fn parse_calendar_pdf(
        &self,
        pdf_name: &str,
        pdf_bytes: &[u8],
    ) -> Result<(Uuid, Vec<AiProposal>), AiMailError> {
        let now = Utc::now();
        let provider_cfg = self.get_provider_config()?;
        let api_key = self
            .secrets
            .get_secret(LLM_SECRET_SERVICE, "default")?
            .unwrap_or_default();

        if provider_cfg.preset != LlmPresetKind::Custom
            && !provider_cfg.base_url.starts_with("http://127.0.0.1")
            && !provider_cfg.base_url.starts_with("http://localhost")
            && api_key.trim().is_empty()
        {
            return Err(AiMailError::MissingApiKey);
        }

        let prepared = prepare_calendar_pdf(
            pdf_name,
            pdf_bytes,
            &provider_cfg,
            self.rasterizer.as_ref(),
            &self.cache_dir.join("calendar_pdf"),
        )?;

        let llm_req = LlmStructuredRequest {
            source_kind: AiSourceKind::AcademicCalendarPdf,
            source_ref: pdf_name.to_string(),
            system_prompt: "You are a university academic calendar parser. Extract holidays (HOLIDAY), holiday class cancellations (HOLIDAY_CANCEL), and day-of-week substitutions (DAY_SUBSTITUTION). Include exact 1-based page_number and verbatim evidence_quote. Return valid JSON matching the schema.".into(),
            user_prompt: prepared.prompt_text,
            schema_name: "academic_calendar_rules".into(),
            json_schema: calendar_pdf_extraction_json_schema(),
            attachments: prepared.attachments,
        };

        let result = invoke_audited_json::<LlmCalendarPdfExtractionResponse>(
            &self.http,
            &self.conn,
            &provider_cfg,
            &api_key,
            &llm_req,
        )
        .await?;

        let mut proposals = Vec::new();
        let conn = self.conn.lock().map_err(|_| AiMailError::Validation("mutex poisoned".into()))?;
        for rule in &result.parsed.rules {
            let actions = convert_calendar_rule_to_actions(rule, now)?;
            for (_date, action) in actions {
                let proposal = AiProposal {
                    id: Uuid::now_v7(),
                    trace_id: Some(result.trace_id),
                    source_type: AiSourceKind::AcademicCalendarPdf,
                    source_ref: pdf_name.to_string(),
                    source_sender: None,
                    source_summary: result.parsed.summary.clone(),
                    pdf_page_number: Some(rule.page_number),
                    evidence_quote: Some(rule.evidence_quote.clone()),
                    status: ProposalStatus::Pending,
                    action,
                    conflicts: vec![],
                    committed_entity_id: None,
                    created_at: now,
                    reviewed_at: None,
                };
                insert_proposal(&conn, &proposal)?;
                proposals.push(proposal);
            }
        }

        let _ = record_system_log(
            &conn,
            LogLevel::Info,
            "ai_calendar_pdf",
            &format!(
                "parsed academic calendar '{}' ({} pages, route {:?}) -> {} pending proposal(s) (trace {})",
                pdf_name, prepared.page_count, prepared.route, proposals.len(), result.trace_id
            ),
            None,
            &[],
            now,
        );

        Ok((result.trace_id, proposals))
    }

    // ------------------------------------------------------------------
    // Proposals, Logs & Retention Cleanup
    // ------------------------------------------------------------------
    /// Badge refreshes should not read mail evidence or deserialize proposal actions.
    pub fn pending_proposal_counts(&self) -> Result<(usize, usize), AiMailError> {
        let conn = self.conn.lock().map_err(|_| AiMailError::Validation("mutex poisoned".into()))?;
        Ok(conn.query_row(
            "SELECT COUNT(CASE WHEN source_type = ?1 THEN 1 END),
                    COUNT(CASE WHEN source_type = ?2 THEN 1 END)
             FROM active_ai_proposals WHERE status = ?3",
            params![
                AiSourceKind::Email.as_str(),
                AiSourceKind::AcademicCalendarPdf.as_str(),
                ProposalStatus::Pending.as_str(),
            ],
            |row| Ok((row.get::<_, i64>(0)? as usize, row.get::<_, i64>(1)? as usize)),
        )?)
    }

    pub fn list_proposals(&self, status_filter: Option<&str>) -> Result<Vec<AiProposal>, AiMailError> {
        let conn = self.conn.lock().map_err(|_| AiMailError::Validation("mutex poisoned".into()))?;
        list_proposals(&conn, status_filter)
    }

    pub fn approve_proposal(
        &self,
        proposal_id: Uuid,
        edited_action: Option<ProposalActionPayload>,
        authority: &AuthoritySyncEngine,
        now: DateTime<Utc>,
    ) -> Result<AiProposal, AiMailError> {
        let conn = self.conn.lock().map_err(|_| AiMailError::Validation("mutex poisoned".into()))?;
        let p = commit_proposal_to_authority(&conn, proposal_id, edited_action, authority, now)?;
        let _ = record_system_log(
            &conn,
            LogLevel::Info,
            "ai_proposals",
            &format!("approved proposal {} ({:?})", p.id, p.status),
            None,
            &[],
            now,
        );
        Ok(p)
    }

    pub fn reject_proposal(
        &self,
        proposal_id: Uuid,
        now: DateTime<Utc>,
    ) -> Result<AiProposal, AiMailError> {
        let conn = self.conn.lock().map_err(|_| AiMailError::Validation("mutex poisoned".into()))?;
        let p = reject_proposal(&conn, proposal_id, now)?;
        let _ = record_system_log(
            &conn,
            LogLevel::Info,
            "ai_proposals",
            &format!("rejected proposal {}", p.id),
            None,
            &[],
            now,
        );
        Ok(p)
    }

    pub fn log_system(
        &self,
        level: LogLevel,
        module: &str,
        message: &str,
        context: Option<&serde_json::Value>,
    ) -> Result<Uuid, AiMailError> {
        let conn = self.conn.lock().map_err(|_| AiMailError::Validation("mutex poisoned".into()))?;
        record_system_log(&conn, level, module, message, context, &[], Utc::now())
    }

    pub fn query_system_logs(
        &self,
        level_filter: Option<&str>,
        module_filter: Option<&str>,
        search: Option<&str>,
        limit: usize,
    ) -> Result<Vec<SystemLogEntry>, AiMailError> {
        let conn = self.conn.lock().map_err(|_| AiMailError::Validation("mutex poisoned".into()))?;
        query_system_logs(&conn, level_filter, module_filter, search, limit)
    }

    pub fn list_ai_traces(
        &self,
        source_kind_filter: Option<&str>,
        search: Option<&str>,
        limit: usize,
    ) -> Result<Vec<AiInvocationSummary>, AiMailError> {
        let conn = self.conn.lock().map_err(|_| AiMailError::Validation("mutex poisoned".into()))?;
        list_ai_invocations(&conn, source_kind_filter, search, limit)
    }

    pub fn get_ai_trace(&self, trace_id: Uuid) -> Result<Option<AiInvocationRecord>, AiMailError> {
        let conn = self.conn.lock().map_err(|_| AiMailError::Validation("mutex poisoned".into()))?;
        get_ai_invocation_detail(&conn, trace_id)
    }

    pub fn get_ai_trace_file(
        &self,
        trace_id: Uuid,
        file_id: Uuid,
    ) -> Result<Option<AiLoggedFile>, AiMailError> {
        let conn = self.conn.lock().map_err(|_| AiMailError::Validation("mutex poisoned".into()))?;
        get_ai_logged_file(&conn, trace_id, file_id)
    }

    pub fn run_cleanup(
        &self,
        retention_days: i64,
        now: DateTime<Utc>,
    ) -> Result<CleanupReport, AiMailError> {
        let conn = self.conn.lock().map_err(|_| AiMailError::Validation("mutex poisoned".into()))?;
        run_retention_cleanup(&conn, &self.cache_dir, retention_days, now)
    }

    /// Test helper allowing backdating a log timestamp for retention-cleanup verification.
    pub fn backdate_log_entries_for_test(&self, created_at: DateTime<Utc>) -> Result<(), AiMailError> {
        let conn = self.conn.lock().map_err(|_| AiMailError::Validation("mutex poisoned".into()))?;
        let ts = created_at.to_rfc3339();
        conn.execute("UPDATE system_logs SET created_at = ?1", params![ts])?;
        conn.execute("UPDATE ai_invocation_logs SET created_at = ?1", params![ts])?;
        Ok(())
    }
}

fn build_repo_from_snapshot(
    snapshot: &schedule_core::ScheduleSnapshot,
) -> Result<ScheduleRepository, AiMailError> {
    let repo = ScheduleRepository::open_in_memory()?;
    let now = Utc::now();
    for s in &snapshot.semesters {
        let _ = repo.apply_entity_snapshot("SEMESTER", s.id, s.rev, s.deleted_at, &serde_json::to_string(s)?, now);
    }
    for c in &snapshot.courses {
        let _ = repo.apply_entity_snapshot("COURSE", c.id, c.rev, c.deleted_at, &serde_json::to_string(c)?, now);
    }
    for e in &snapshot.exams {
        let _ = repo.apply_entity_snapshot("EXAM", e.id, e.rev, e.deleted_at, &serde_json::to_string(e)?, now);
    }
    for a in &snapshot.activities {
        let _ = repo.apply_entity_snapshot("ACTIVITY", a.id, a.rev, a.deleted_at, &serde_json::to_string(a)?, now);
    }
    for p in &snapshot.personal_events {
        let _ = repo.apply_entity_snapshot("PERSONAL_EVENT", p.id, p.rev, p.deleted_at, &serde_json::to_string(p)?, now);
    }
    for ex in &snapshot.recurrence_exceptions {
        let _ = repo.apply_entity_snapshot("RECURRENCE_EXCEPTION", ex.id, ex.rev, ex.deleted_at, &serde_json::to_string(ex)?, now);
    }
    for h in &snapshot.holidays {
        let _ = repo.apply_entity_snapshot("HOLIDAY", h.id, h.rev, h.deleted_at, &serde_json::to_string(h)?, now);
    }
    for d in &snapshot.day_overrides {
        let _ = repo.apply_entity_snapshot("CALENDAR_DAY_OVERRIDE", d.id, d.rev, d.deleted_at, &serde_json::to_string(d)?, now);
    }
    for i in &snapshot.instance_overrides {
        let _ = repo.apply_entity_snapshot("COURSE_INSTANCE_OVERRIDE", i.id, i.rev, i.deleted_at, &serde_json::to_string(i)?, now);
    }
    for c in &snapshot.canvas_deadlines {
        let _ = repo.apply_entity_snapshot("CANVAS_DEADLINE", c.id, c.rev, c.deleted_at, &serde_json::to_string(c)?, now);
    }
    Ok(repo)
}
