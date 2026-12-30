use std::fs;
use std::path::{Path, PathBuf};

use chrono::{DateTime, Duration, Utc};
use regex::Regex;
use rusqlite::{params, Connection, OptionalExtension};
use serde::{Deserialize, Serialize};
use thiserror::Error;
use uuid::Uuid;

#[derive(Debug, Error)]
pub enum AiMailError {
    #[error("Message unavailable, in progress or requires explicit retry")]
    MessageUnavailable,
    #[error("LLM API key is not configured. Open Settings → Model to set an API key.")]
    MissingApiKey,
    #[error("validation error: {0}")]
    Validation(String),
    #[error("not found: {0}")]
    NotFound(String),
    #[error("database error: {0}")]
    Database(#[from] rusqlite::Error),
    #[error("io error: {0}")]
    Io(#[from] std::io::Error),
    #[error("http error: {0}")]
    Http(#[from] reqwest::Error),
    #[error("serialization error: {0}")]
    Serialization(#[from] serde_json::Error),
    #[error("llm capability error: {0}")]
    Capability(#[from] crate::llm_presets::LlmCapabilityError),
    #[error("llm provider error ({status}): {body}")]
    LlmHttp { status: u16, body: String },
    #[error("llm schema validation failed (trace {trace_id}): {message}")]
    SchemaValidation { trace_id: Uuid, message: String },
    #[error("pdf error: {0}")]
    Pdf(String),
    #[error("mime parse error: {0}")]
    Mime(String),
    #[error("imap error: {0}")]
    Imap(#[from] crate::imap_client::ImapError),
    #[error("oauth error: {0}")]
    OAuth(#[from] crate::oauth_m365::OAuthError),
    #[error("{0}")]
    Secret(#[from] crate::credential_store::SecretStoreError),
    #[error("sync error: {0}")]
    Sync(#[from] sync_engine::SyncError),
    #[error("core error: {0}")]
    Core(#[from] schedule_core::CoreError),
}

#[derive(Debug, Clone, Copy, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "SCREAMING_SNAKE_CASE")]
pub enum LogLevel {
    Debug,
    Info,
    Warn,
    Error,
}

impl LogLevel {
    pub fn as_str(self) -> &'static str {
        match self {
            Self::Debug => "DEBUG",
            Self::Info => "INFO",
            Self::Warn => "WARN",
            Self::Error => "ERROR",
        }
    }
}

#[derive(Debug, Clone, Copy, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "SCREAMING_SNAKE_CASE")]
pub enum AiSourceKind {
    Email,
    AcademicCalendarPdf,
}

impl AiSourceKind {
    pub fn as_str(self) -> &'static str {
        match self {
            Self::Email => "EMAIL",
            Self::AcademicCalendarPdf => "ACADEMIC_CALENDAR_PDF",
        }
    }
}

#[derive(Debug, Clone, Copy, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "SCREAMING_SNAKE_CASE")]
pub enum AiFileRole {
    EmailCidImage,
    EmailExternalImage,
    EmailAttachmentImage,
    EmailPdfAttachment,
    CalendarNativePdf,
    CalendarPagePng,
}

impl AiFileRole {
    pub fn as_str(self) -> &'static str {
        match self {
            Self::EmailCidImage => "EMAIL_CID_IMAGE",
            Self::EmailExternalImage => "EMAIL_EXTERNAL_IMAGE",
            Self::EmailAttachmentImage => "EMAIL_ATTACHMENT_IMAGE",
            Self::EmailPdfAttachment => "EMAIL_PDF_ATTACHMENT",
            Self::CalendarNativePdf => "CALENDAR_NATIVE_PDF",
            Self::CalendarPagePng => "CALENDAR_PAGE_PNG",
        }
    }
}

#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct SystemLogEntry {
    pub id: Uuid,
    pub created_at: DateTime<Utc>,
    pub level: LogLevel,
    pub module: String,
    pub message: String,
    pub context_json: Option<String>,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct AiLoggedFile {
    pub file_id: Uuid,
    pub trace_id: Uuid,
    pub ordinal: usize,
    pub role: AiFileRole,
    pub original_name: String,
    pub mime_type: String,
    pub byte_size: u64,
    pub sha256_hex: String,
    pub local_cache_path: String,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct AiInvocationSummary {
    pub trace_id: Uuid,
    pub created_at: DateTime<Utc>,
    pub source_kind: AiSourceKind,
    pub source_ref: String,
    pub preset: String,
    pub protocol: String,
    pub model_id: String,
    pub http_status: Option<u16>,
    pub latency_ms: u64,
    pub total_tokens: Option<u32>,
    pub validation_status: String,
    pub file_count: usize,
    pub proposal_count: usize,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct AiInvocationRecord {
    pub trace_id: Uuid,
    pub created_at: DateTime<Utc>,
    pub source_kind: AiSourceKind,
    pub source_ref: String,
    pub preset: String,
    pub protocol: String,
    pub endpoint_url_redacted: String,
    pub model_id: String,
    pub system_prompt: String,
    pub user_prompt: String,
    pub schema_json: String,
    pub http_status: Option<u16>,
    pub latency_ms: u64,
    pub prompt_tokens: Option<u32>,
    pub completion_tokens: Option<u32>,
    pub total_tokens: Option<u32>,
    pub raw_response_body: String,
    pub extracted_content: Option<String>,
    pub reasoning_content: Option<String>,
    pub validation_status: String,
    pub validation_error: Option<String>,
    pub files: Vec<AiLoggedFile>,
    pub proposal_ids: Vec<Uuid>,
}

#[derive(Debug, Clone, Default, Serialize, Deserialize)]
pub struct CleanupReport {
    pub deleted_system_logs: usize,
    pub deleted_ai_traces: usize,
    pub skipped_pending_proposal_traces: usize,
    pub deleted_cache_files: usize,
    pub deleted_processed_messages: usize,
}

/// Redacts Bearer tokens, Gemini API key headers/queries, passwords, and explicit secrets.
pub fn redact_secrets(input: &str, extra_secrets: &[&str]) -> String {
    let mut out = input.to_string();
    for secret in extra_secrets {
        if !secret.is_empty() {
            out = out.replace(secret, "[REDACTED]");
        }
    }
    let bearer_re = Regex::new(r"(?i)(Bearer\s+)[A-Za-z0-9\-._~+/=]{6,}").expect("valid regex");
    out = bearer_re.replace_all(&out, "${1}[REDACTED]").to_string();

    let goog_re =
        Regex::new(r"(?i)(x-goog-api-key\s*[:=]\s*)[A-Za-z0-9\-._~+/=]{4,}").expect("valid regex");
    out = goog_re.replace_all(&out, "${1}[REDACTED]").to_string();

    let qkey_re =
        Regex::new(r"(?i)([?&](?:key|api_key|access_token|refresh_token)=)[^&\s]+")
            .expect("valid regex");
    out = qkey_re.replace_all(&out, "${1}[REDACTED]").to_string();

    let pw_re =
        Regex::new(r"(?i)(password\s*[:=]\s*)[^\s,;]+").expect("valid regex");
    out = pw_re.replace_all(&out, "${1}[REDACTED]").to_string();

    out
}

pub fn init_ai_mail_schema(conn: &Connection) -> Result<(), AiMailError> {
    conn.execute_batch("PRAGMA foreign_keys = ON;")?;
    conn.execute_batch(
        r#"
        CREATE TABLE IF NOT EXISTS system_logs (
            id TEXT PRIMARY KEY NOT NULL,
            created_at TEXT NOT NULL,
            level TEXT NOT NULL,
            module TEXT NOT NULL,
            message TEXT NOT NULL,
            context_json TEXT
        );
        CREATE INDEX IF NOT EXISTS idx_system_logs_created_at
            ON system_logs(created_at DESC);

        CREATE TABLE IF NOT EXISTS ai_invocation_logs (
            trace_id TEXT PRIMARY KEY NOT NULL,
            created_at TEXT NOT NULL,
            source_kind TEXT NOT NULL,
            source_ref TEXT NOT NULL,
            preset TEXT NOT NULL,
            protocol TEXT NOT NULL,
            endpoint_url_redacted TEXT NOT NULL,
            model_id TEXT NOT NULL,
            system_prompt TEXT NOT NULL,
            user_prompt TEXT NOT NULL,
            schema_json TEXT NOT NULL,
            http_status INTEGER,
            latency_ms INTEGER NOT NULL,
            prompt_tokens INTEGER,
            completion_tokens INTEGER,
            total_tokens INTEGER,
            raw_response_body TEXT NOT NULL,
            extracted_content TEXT,
            reasoning_content TEXT,
            validation_status TEXT NOT NULL,
            validation_error TEXT
        );
        CREATE INDEX IF NOT EXISTS idx_ai_traces_created_at
            ON ai_invocation_logs(created_at DESC);

        CREATE TABLE IF NOT EXISTS ai_invocation_files (
            file_id TEXT PRIMARY KEY NOT NULL,
            trace_id TEXT NOT NULL,
            ordinal INTEGER NOT NULL,
            role TEXT NOT NULL,
            original_name TEXT NOT NULL,
            mime_type TEXT NOT NULL,
            byte_size INTEGER NOT NULL,
            sha256_hex TEXT NOT NULL,
            local_cache_path TEXT NOT NULL,
            FOREIGN KEY (trace_id) REFERENCES ai_invocation_logs(trace_id) ON DELETE CASCADE
        );
        CREATE INDEX IF NOT EXISTS idx_ai_files_trace_id
            ON ai_invocation_files(trace_id, ordinal);

        CREATE TABLE IF NOT EXISTS mail_accounts (
            id TEXT PRIMARY KEY NOT NULL,
            provider_kind TEXT NOT NULL,
            email TEXT NOT NULL,
            host TEXT NOT NULL,
            port INTEGER NOT NULL,
            tls_mode TEXT NOT NULL,
            send_client_id INTEGER NOT NULL DEFAULT 0,
            oauth_client_id TEXT,
            oauth_tenant TEXT,
            last_uid INTEGER NOT NULL DEFAULT 0,
            enabled INTEGER NOT NULL DEFAULT 1,
            created_at TEXT NOT NULL
        );

        CREATE TABLE IF NOT EXISTS mail_filter_rules (
            id INTEGER PRIMARY KEY CHECK (id = 1),
            config_json TEXT NOT NULL,
            updated_at TEXT NOT NULL
        );

        CREATE TABLE IF NOT EXISTS mail_account_filters (
            account_id TEXT PRIMARY KEY REFERENCES mail_accounts(id) ON DELETE CASCADE,
            config_json TEXT NOT NULL
        );

        CREATE TABLE IF NOT EXISTS mail_processed_messages (
            account_id TEXT NOT NULL,
            message_key TEXT NOT NULL,
            subject TEXT NOT NULL,
            sender TEXT NOT NULL,
            filter_decision TEXT NOT NULL,
            trace_id TEXT,
            raw_cache_path TEXT,
            processed_at TEXT NOT NULL,
            PRIMARY KEY (account_id, message_key)
        );
        CREATE INDEX IF NOT EXISTS idx_mail_processed_trace
            ON mail_processed_messages(trace_id) WHERE trace_id IS NOT NULL;
        CREATE INDEX IF NOT EXISTS idx_mail_skipped_time
            ON mail_processed_messages(processed_at DESC) WHERE trace_id IS NULL;

        CREATE TABLE IF NOT EXISTS ai_provider_settings (
            id INTEGER PRIMARY KEY CHECK (id = 1),
            config_json TEXT NOT NULL,
            updated_at TEXT NOT NULL
        );

        CREATE TABLE IF NOT EXISTS ai_proposals (
            id TEXT PRIMARY KEY NOT NULL,
            trace_id TEXT,
            source_type TEXT NOT NULL,
            source_ref TEXT NOT NULL,
            source_summary TEXT NOT NULL,
            pdf_page_number INTEGER,
            evidence_quote TEXT,
            status TEXT NOT NULL,
            action_json TEXT NOT NULL,
            conflicts_json TEXT NOT NULL,
            committed_entity_id TEXT,
            created_at TEXT NOT NULL,
            reviewed_at TEXT
        );
        CREATE INDEX IF NOT EXISTS idx_ai_proposals_trace
            ON ai_proposals(trace_id) WHERE trace_id IS NOT NULL;
        CREATE INDEX IF NOT EXISTS idx_ai_proposals_status
            ON ai_proposals(status, created_at DESC);
        "#,
    )?;
    // Old versions used a missing trace to mean "filtered". From now on an
    // unsubmitted email also has no trace, so migrate that distinction once.
    let tx = conn.unchecked_transaction()?;
    let migrated: bool = tx.query_row(
        "SELECT EXISTS (SELECT 1 FROM pragma_table_info('mail_processed_messages') WHERE name='message_id')",
        [], |r| r.get(0),
    )?;
    if !migrated {
        tx.execute_batch("
            ALTER TABLE mail_processed_messages ADD COLUMN message_id TEXT;
            ALTER TABLE mail_processed_messages ADD COLUMN is_filtered INTEGER NOT NULL DEFAULT 0;
            ALTER TABLE mail_processed_messages ADD COLUMN summary TEXT NOT NULL DEFAULT '';
            ALTER TABLE mail_processed_messages ADD COLUMN sending INTEGER NOT NULL DEFAULT 0;
            UPDATE mail_processed_messages SET is_filtered = trace_id IS NULL,
                summary = COALESCE((SELECT source_summary FROM ai_proposals p
                           WHERE p.trace_id = mail_processed_messages.trace_id LIMIT 1), '');
        ")?;
        let ids = tx.prepare("SELECT rowid FROM mail_processed_messages")?
            .query_map([], |r| r.get::<_, i64>(0))?.collect::<rusqlite::Result<Vec<_>>>()?;
        for rowid in ids {
            tx.execute("UPDATE mail_processed_messages SET message_id=? WHERE rowid=?",
                params![Uuid::now_v7().to_string(), rowid])?;
        }
    }
    if !tx.query_row("SELECT EXISTS (SELECT 1 FROM pragma_table_info('mail_processed_messages')
                    WHERE name='excluded_at')", [], |r| r.get::<_, bool>(0))? {
        tx.execute_batch("ALTER TABLE mail_processed_messages ADD COLUMN excluded_at TEXT;")?;
    }
    if !tx.query_row("SELECT EXISTS (SELECT 1 FROM pragma_table_info('mail_processed_messages')
                    WHERE name='imap_day')", [], |r| r.get::<_, bool>(0))? {
        tx.execute_batch("
            ALTER TABLE mail_processed_messages ADD COLUMN imap_day TEXT;
            ALTER TABLE mail_processed_messages ADD COLUMN expired INTEGER NOT NULL DEFAULT 0;
            ALTER TABLE mail_processed_messages ADD COLUMN attempted INTEGER NOT NULL DEFAULT 0;
            UPDATE mail_processed_messages SET attempted=1 WHERE trace_id IS NOT NULL;
            DROP VIEW IF EXISTS active_ai_proposals;
        ")?;
    }
    tx.execute_batch("
        CREATE VIEW IF NOT EXISTS active_ai_proposals AS
            SELECT p.* FROM ai_proposals p WHERE p.status <> 'PENDING'
                OR NOT EXISTS(SELECT 1 FROM mail_processed_messages m WHERE m.trace_id=p.trace_id
                    AND (m.is_filtered=1 OR m.expired=1));
        CREATE INDEX IF NOT EXISTS idx_mail_imap_day ON mail_processed_messages(account_id,expired,imap_day);
        CREATE UNIQUE INDEX IF NOT EXISTS idx_mail_message_id ON mail_processed_messages(message_id);
        CREATE INDEX IF NOT EXISTS idx_mail_inbox ON mail_processed_messages(is_filtered, processed_at DESC);
        CREATE TABLE IF NOT EXISTS mail_sources (
            message_id TEXT PRIMARY KEY NOT NULL,
            mime BLOB NOT NULL
        );
        UPDATE mail_processed_messages SET sending=0 WHERE sending=1;
    ")?;
    tx.commit()?;
    Ok(())
}

pub fn record_system_log(
    conn: &Connection,
    level: LogLevel,
    module: &str,
    message: &str,
    context: Option<&serde_json::Value>,
    extra_secrets: &[&str],
    now: DateTime<Utc>,
) -> Result<Uuid, AiMailError> {
    let id = Uuid::now_v7();
    let msg_redacted = redact_secrets(message, extra_secrets);
    let ctx_redacted = context
        .map(|v| redact_secrets(&v.to_string(), extra_secrets));
    conn.execute(
        r#"
        INSERT INTO system_logs (id, created_at, level, module, message, context_json)
        VALUES (?1, ?2, ?3, ?4, ?5, ?6)
        "#,
        params![
            id.to_string(),
            now.to_rfc3339(),
            level.as_str(),
            module,
            msg_redacted,
            ctx_redacted,
        ],
    )?;
    Ok(id)
}

pub fn query_system_logs(
    conn: &Connection,
    level_filter: Option<&str>,
    module_filter: Option<&str>,
    search: Option<&str>,
    limit: usize,
) -> Result<Vec<SystemLogEntry>, AiMailError> {
    let mut stmt = conn.prepare(
        r#"
        SELECT id, created_at, level, module, message, context_json
        FROM system_logs
        WHERE (?1 IS NULL OR level = ?1)
          AND (?2 IS NULL OR module LIKE '%' || ?2 || '%')
          AND (?3 IS NULL OR message LIKE '%' || ?3 || '%' OR COALESCE(context_json, '') LIKE '%' || ?3 || '%')
        ORDER BY created_at DESC
        LIMIT ?4
        "#,
    )?;
    let rows = stmt.query_map(
        params![
            level_filter.filter(|s| !s.trim().is_empty()),
            module_filter.filter(|s| !s.trim().is_empty()),
            search.filter(|s| !s.trim().is_empty()),
            limit.clamp(1, 500) as i64,
        ],
        |r| {
            Ok((
                r.get::<_, String>(0)?,
                r.get::<_, String>(1)?,
                r.get::<_, String>(2)?,
                r.get::<_, String>(3)?,
                r.get::<_, String>(4)?,
                r.get::<_, Option<String>>(5)?,
            ))
        },
    )?;

    let mut out = Vec::new();
    for item in rows {
        let (id_s, ca_s, lvl_s, module, message, context_json) = item?;
        let level = match lvl_s.as_str() {
            "DEBUG" => LogLevel::Debug,
            "WARN" => LogLevel::Warn,
            "ERROR" => LogLevel::Error,
            _ => LogLevel::Info,
        };
        out.push(SystemLogEntry {
            id: parse_uuid(&id_s)?,
            created_at: parse_dt(&ca_s)?,
            level,
            module,
            message,
            context_json,
        });
    }
    Ok(out)
}

pub fn record_ai_invocation(
    conn: &Connection,
    rec: &AiInvocationRecord,
    extra_secrets: &[&str],
) -> Result<(), AiMailError> {
    conn.execute(
        r#"
        INSERT INTO ai_invocation_logs (
            trace_id, created_at, source_kind, source_ref, preset, protocol,
            endpoint_url_redacted, model_id, system_prompt, user_prompt, schema_json,
            http_status, latency_ms, prompt_tokens, completion_tokens, total_tokens,
            raw_response_body, extracted_content, reasoning_content, validation_status, validation_error
        ) VALUES (?1, ?2, ?3, ?4, ?5, ?6, ?7, ?8, ?9, ?10, ?11, ?12, ?13, ?14, ?15, ?16, ?17, ?18, ?19, ?20, ?21)
        "#,
        params![
            rec.trace_id.to_string(),
            rec.created_at.to_rfc3339(),
            rec.source_kind.as_str(),
            rec.source_ref,
            rec.preset,
            rec.protocol,
            redact_secrets(&rec.endpoint_url_redacted, extra_secrets),
            rec.model_id,
            redact_secrets(&rec.system_prompt, extra_secrets),
            redact_secrets(&rec.user_prompt, extra_secrets),
            rec.schema_json,
            rec.http_status.map(|s| s as i64),
            rec.latency_ms as i64,
            rec.prompt_tokens.map(|v| v as i64),
            rec.completion_tokens.map(|v| v as i64),
            rec.total_tokens.map(|v| v as i64),
            redact_secrets(&rec.raw_response_body, extra_secrets),
            rec.extracted_content
                .as_deref()
                .map(|s| redact_secrets(s, extra_secrets)),
            rec.reasoning_content
                .as_deref()
                .map(|s| redact_secrets(s, extra_secrets)),
            rec.validation_status,
            rec.validation_error
                .as_deref()
                .map(|s| redact_secrets(s, extra_secrets)),
        ],
    )?;

    for f in &rec.files {
        conn.execute(
            r#"
            INSERT INTO ai_invocation_files (
                file_id, trace_id, ordinal, role, original_name, mime_type,
                byte_size, sha256_hex, local_cache_path
            ) VALUES (?1, ?2, ?3, ?4, ?5, ?6, ?7, ?8, ?9)
            "#,
            params![
                f.file_id.to_string(),
                rec.trace_id.to_string(),
                f.ordinal as i64,
                f.role.as_str(),
                f.original_name,
                f.mime_type,
                f.byte_size as i64,
                f.sha256_hex,
                f.local_cache_path,
            ],
        )?;
    }
    Ok(())
}

pub fn list_ai_invocations(
    conn: &Connection,
    source_kind_filter: Option<&str>,
    search: Option<&str>,
    limit: usize,
) -> Result<Vec<AiInvocationSummary>, AiMailError> {
    let mut stmt = conn.prepare(
        r#"
        SELECT l.trace_id, l.created_at, l.source_kind, l.source_ref, l.preset, l.protocol,
               l.model_id, l.http_status, l.latency_ms, l.total_tokens, l.validation_status,
               (SELECT COUNT(*) FROM ai_invocation_files f WHERE f.trace_id = l.trace_id),
               (SELECT COUNT(*) FROM ai_proposals p WHERE p.trace_id = l.trace_id)
        FROM ai_invocation_logs l
        WHERE (?1 IS NULL OR l.source_kind = ?1)
          AND (?2 IS NULL OR l.source_ref LIKE '%' || ?2 || '%' OR l.user_prompt LIKE '%' || ?2 || '%' OR l.raw_response_body LIKE '%' || ?2 || '%')
        ORDER BY l.created_at DESC
        LIMIT ?3
        "#,
    )?;
    let rows = stmt.query_map(
        params![
            source_kind_filter.filter(|s| !s.trim().is_empty()),
            search.filter(|s| !s.trim().is_empty()),
            limit.clamp(1, 200) as i64,
        ],
        |r| {
            Ok((
                r.get::<_, String>(0)?,
                r.get::<_, String>(1)?,
                r.get::<_, String>(2)?,
                r.get::<_, String>(3)?,
                r.get::<_, String>(4)?,
                r.get::<_, String>(5)?,
                r.get::<_, String>(6)?,
                r.get::<_, Option<i64>>(7)?,
                r.get::<_, i64>(8)?,
                r.get::<_, Option<i64>>(9)?,
                r.get::<_, String>(10)?,
                r.get::<_, i64>(11)?,
                r.get::<_, i64>(12)?,
            ))
        },
    )?;

    let mut out = Vec::new();
    for item in rows {
        let (tid, ca, sk, sr, preset, proto, model, status, lat, tok, vstat, fc, pc) = item?;
        out.push(AiInvocationSummary {
            trace_id: parse_uuid(&tid)?,
            created_at: parse_dt(&ca)?,
            source_kind: parse_source_kind(&sk),
            source_ref: sr,
            preset,
            protocol: proto,
            model_id: model,
            http_status: status.map(|s| s as u16),
            latency_ms: lat as u64,
            total_tokens: tok.map(|t| t as u32),
            validation_status: vstat,
            file_count: fc as usize,
            proposal_count: pc as usize,
        });
    }
    Ok(out)
}

pub fn get_ai_invocation_detail(
    conn: &Connection,
    trace_id: Uuid,
) -> Result<Option<AiInvocationRecord>, AiMailError> {
    let tid_s = trace_id.to_string();
    let row = conn
        .query_row(
            r#"
            SELECT trace_id, created_at, source_kind, source_ref, preset, protocol,
                   endpoint_url_redacted, model_id, system_prompt, user_prompt, schema_json,
                   http_status, latency_ms, prompt_tokens, completion_tokens, total_tokens,
                   raw_response_body, extracted_content, reasoning_content, validation_status, validation_error
            FROM ai_invocation_logs WHERE trace_id = ?1
            "#,
            params![tid_s],
            |r| {
                Ok((
                    r.get::<_, String>(0)?,
                    r.get::<_, String>(1)?,
                    r.get::<_, String>(2)?,
                    r.get::<_, String>(3)?,
                    r.get::<_, String>(4)?,
                    r.get::<_, String>(5)?,
                    r.get::<_, String>(6)?,
                    r.get::<_, String>(7)?,
                    r.get::<_, String>(8)?,
                    r.get::<_, String>(9)?,
                    r.get::<_, String>(10)?,
                    r.get::<_, Option<i64>>(11)?,
                    r.get::<_, i64>(12)?,
                    r.get::<_, Option<i64>>(13)?,
                    r.get::<_, Option<i64>>(14)?,
                    r.get::<_, Option<i64>>(15)?,
                    r.get::<_, String>(16)?,
                    r.get::<_, Option<String>>(17)?,
                    r.get::<_, Option<String>>(18)?,
                    r.get::<_, String>(19)?,
                    r.get::<_, Option<String>>(20)?,
                ))
            },
        )
        .optional()?;

    let Some((
        tid,
        ca,
        sk,
        sr,
        preset,
        proto,
        ep,
        model,
        sys,
        usr,
        schema,
        status,
        lat,
        pt,
        ct,
        tt,
        raw,
        ext,
        reas,
        vstat,
        verr,
    )) = row
    else {
        return Ok(None);
    };

    let mut fstmt = conn.prepare(
        r#"
        SELECT file_id, trace_id, ordinal, role, original_name, mime_type,
               byte_size, sha256_hex, local_cache_path
        FROM ai_invocation_files WHERE trace_id = ?1 ORDER BY ordinal ASC
        "#,
    )?;
    let frows = fstmt.query_map(params![tid_s], |r| {
        Ok((
            r.get::<_, String>(0)?,
            r.get::<_, String>(1)?,
            r.get::<_, i64>(2)?,
            r.get::<_, String>(3)?,
            r.get::<_, String>(4)?,
            r.get::<_, String>(5)?,
            r.get::<_, i64>(6)?,
            r.get::<_, String>(7)?,
            r.get::<_, String>(8)?,
        ))
    })?;
    let mut files = Vec::new();
    for fi in frows {
        let (fid, ftid, ord, role_s, name, mime, size, sha, path) = fi?;
        files.push(AiLoggedFile {
            file_id: parse_uuid(&fid)?,
            trace_id: parse_uuid(&ftid)?,
            ordinal: ord as usize,
            role: parse_file_role(&role_s),
            original_name: name,
            mime_type: mime,
            byte_size: size as u64,
            sha256_hex: sha,
            local_cache_path: path,
        });
    }

    let mut pstmt = conn.prepare("SELECT id FROM ai_proposals WHERE trace_id = ?1")?;
    let prows = pstmt.query_map(params![tid_s], |r| r.get::<_, String>(0))?;
    let mut proposal_ids = Vec::new();
    for pid in prows {
        proposal_ids.push(parse_uuid(&pid?)?);
    }

    Ok(Some(AiInvocationRecord {
        trace_id: parse_uuid(&tid)?,
        created_at: parse_dt(&ca)?,
        source_kind: parse_source_kind(&sk),
        source_ref: sr,
        preset,
        protocol: proto,
        endpoint_url_redacted: ep,
        model_id: model,
        system_prompt: sys,
        user_prompt: usr,
        schema_json: schema,
        http_status: status.map(|s| s as u16),
        latency_ms: lat as u64,
        prompt_tokens: pt.map(|v| v as u32),
        completion_tokens: ct.map(|v| v as u32),
        total_tokens: tt.map(|v| v as u32),
        raw_response_body: raw,
        extracted_content: ext,
        reasoning_content: reas,
        validation_status: vstat,
        validation_error: verr,
        files,
        proposal_ids,
    }))
}

pub fn get_ai_logged_file(
    conn: &Connection,
    trace_id: Uuid,
    file_id: Uuid,
) -> Result<Option<AiLoggedFile>, AiMailError> {
    let row = conn
        .query_row(
            r#"
            SELECT file_id, trace_id, ordinal, role, original_name, mime_type,
                   byte_size, sha256_hex, local_cache_path
            FROM ai_invocation_files WHERE trace_id = ?1 AND file_id = ?2
            "#,
            params![trace_id.to_string(), file_id.to_string()],
            |r| {
                Ok((
                    r.get::<_, String>(0)?,
                    r.get::<_, String>(1)?,
                    r.get::<_, i64>(2)?,
                    r.get::<_, String>(3)?,
                    r.get::<_, String>(4)?,
                    r.get::<_, String>(5)?,
                    r.get::<_, i64>(6)?,
                    r.get::<_, String>(7)?,
                    r.get::<_, String>(8)?,
                ))
            },
        )
        .optional()?;
    let Some((fid, ftid, ord, role_s, name, mime, size, sha, path)) = row else {
        return Ok(None);
    };
    Ok(Some(AiLoggedFile {
        file_id: parse_uuid(&fid)?,
        trace_id: parse_uuid(&ftid)?,
        ordinal: ord as usize,
        role: parse_file_role(&role_s),
        original_name: name,
        mime_type: mime,
        byte_size: size as u64,
        sha256_hex: sha,
        local_cache_path: path,
    }))
}

/// Deletes expired system logs, AI invocation logs, and cached files older than `retention_days`.
/// NEVER deletes formal calendar data, and preserves traces still linked to `PENDING` proposals.
pub fn run_retention_cleanup(
    conn: &Connection,
    cache_root_dir: &Path,
    retention_days: i64,
    now: DateTime<Utc>,
) -> Result<CleanupReport, AiMailError> {
    let cutoff = (now - Duration::days(retention_days.max(1))).to_rfc3339();
    let mut report = CleanupReport::default();

    report.deleted_system_logs = conn.execute(
        "DELETE FROM system_logs WHERE created_at < ?1",
        params![cutoff],
    )?;

    let expired_traces: Vec<String> = {
        let mut stmt =
            conn.prepare("SELECT trace_id FROM ai_invocation_logs WHERE created_at < ?1")?;
        let out = stmt
            .query_map(params![cutoff], |r| r.get::<_, String>(0))?
            .collect::<rusqlite::Result<Vec<_>>>()?;
        out
    };

    for tid in expired_traces {
        let has_pending: bool = conn.query_row(
            "SELECT EXISTS(SELECT 1 FROM ai_proposals WHERE trace_id = ?1 AND status = 'PENDING')",
            params![tid],
            |r| r.get(0),
        )?;
        if has_pending {
            report.skipped_pending_proposal_traces += 1;
            continue;
        }

        let file_paths: Vec<String> = {
            let mut fstmt = conn
                .prepare("SELECT local_cache_path FROM ai_invocation_files WHERE trace_id = ?1")?;
            let out = fstmt
                .query_map(params![tid], |r| r.get::<_, String>(0))?
                .collect::<rusqlite::Result<Vec<_>>>()?;
            out
        };
        for path in file_paths {
            let p = PathBuf::from(&path);
            if p.starts_with(cache_root_dir) && p.exists() && fs::remove_file(&p).is_ok() {
                report.deleted_cache_files += 1;
            }
        }
        conn.execute(
            "DELETE FROM ai_invocation_logs WHERE trace_id = ?1",
            params![tid],
        )?;
        report.deleted_ai_traces += 1;
    }

    let old_msgs: Vec<(String, String, Option<String>)> = {
        let mut stmt = conn.prepare(
            "SELECT account_id, message_key, raw_cache_path FROM mail_processed_messages WHERE raw_cache_path IS NOT NULL AND processed_at < ?1",
        )?;
        let out = stmt
            .query_map(params![cutoff], |r| {
                Ok((r.get(0)?, r.get(1)?, r.get(2)?))
            })?
            .collect::<rusqlite::Result<Vec<_>>>()?;
        out
    };
    for (acc, mkey, raw_path) in old_msgs {
        if let Some(rp) = raw_path {
            let p = PathBuf::from(rp);
            if p.starts_with(cache_root_dir) && p.exists() && fs::remove_file(&p).is_ok() {
                report.deleted_cache_files += 1;
            }
        }
        conn.execute(
            "UPDATE mail_processed_messages SET raw_cache_path = NULL WHERE account_id = ?1 AND message_key = ?2",
            params![acc, mkey],
        )?;
        report.deleted_processed_messages += 1;
    }

    Ok(report)
}

fn parse_source_kind(s: &str) -> AiSourceKind {
    match s {
        "ACADEMIC_CALENDAR_PDF" => AiSourceKind::AcademicCalendarPdf,
        _ => AiSourceKind::Email,
    }
}

fn parse_file_role(s: &str) -> AiFileRole {
    match s {
        "EMAIL_CID_IMAGE" => AiFileRole::EmailCidImage,
        "EMAIL_EXTERNAL_IMAGE" => AiFileRole::EmailExternalImage,
        "EMAIL_ATTACHMENT_IMAGE" => AiFileRole::EmailAttachmentImage,
        "EMAIL_PDF_ATTACHMENT" => AiFileRole::EmailPdfAttachment,
        "CALENDAR_NATIVE_PDF" => AiFileRole::CalendarNativePdf,
        _ => AiFileRole::CalendarPagePng,
    }
}

fn parse_uuid(s: &str) -> Result<Uuid, AiMailError> {
    Uuid::parse_str(s).map_err(|e| AiMailError::Validation(format!("invalid uuid '{s}': {e}")))
}

fn parse_dt(s: &str) -> Result<DateTime<Utc>, AiMailError> {
    DateTime::parse_from_rfc3339(s)
        .map(|dt| dt.with_timezone(&Utc))
        .map_err(|e| AiMailError::Validation(format!("invalid datetime '{s}': {e}")))
}
