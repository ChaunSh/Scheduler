use super::*;
use dom_query::Document;
use mail_parser::MimeHeaders;

const MAX_BODY_CHARS: usize = 120_000;
const MAX_ATTACHMENT_BYTES: usize = 12 * 1024 * 1024;

#[derive(Debug, Serialize)]
pub struct InboxMessage {
    pub message_id: String,
    pub subject: String,
    pub sender: String,
    pub processed_at: String,
    pub trace_id: Option<String>,
    pub summary: String,
    pub has_source: bool,
    pub has_audit: bool,
    pub sending: bool,
    pub attempted: bool,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct InboxMessageAttachment {
    pub index: usize,
    pub name: String,
    pub mime_type: String,
    pub byte_size: usize,
    pub is_inline: bool,
    pub is_image: bool,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct InboxMessageContent {
    pub message_id: String,
    pub subject: String,
    pub sender: String,
    pub to: Vec<String>,
    pub cc: Vec<String>,
    pub date: Option<String>,
    pub body_text: String,
    pub is_truncated: bool,
    pub attachments: Vec<InboxMessageAttachment>,
}

fn format_address_list(addr: Option<&mail_parser::Address<'_>>) -> Vec<String> {
    let Some(addr) = addr else {
        return Vec::new();
    };
    addr.iter()
        .filter_map(|a| match (a.name(), a.address()) {
            (Some(n), Some(email)) => Some(format!("{n} <{email}>")),
            (None, Some(email)) => Some(email.to_string()),
            (Some(n), None) => Some(n.to_string()),
            (None, None) => None,
        })
        .collect()
}

fn normalize_readable_text(raw: &str) -> String {
    let normalized = raw.replace("\r\n", "\n").replace('\r', "\n");
    let mut lines = Vec::new();
    let mut blank_run = 0usize;
    for line in normalized.lines() {
        let trimmed = line.trim_end();
        if trimmed.is_empty() {
            blank_run += 1;
            if blank_run <= 1 && !lines.is_empty() {
                lines.push(String::new());
            }
        } else {
            blank_run = 0;
            lines.push(trimmed.to_string());
        }
    }
    while lines.last().is_some_and(String::is_empty) {
        lines.pop();
    }
    lines.join("\n")
}

fn sanitize_html_for_preview(html: &str) -> String {
    let doc = Document::from(html);
    for sel in ["script", "style", "head", "noscript", "iframe", "object", "embed"] {
        doc.select(sel).remove();
    }
    for img in doc.select("img").iter() {
        let alt = img.attr("alt").map(|s| s.trim().to_string()).unwrap_or_default();
        if alt.is_empty() {
            img.remove();
        } else {
            let marker = format!(" [Image: {alt}] ");
            img.replace_with_html(marker.as_str());
        }
    }
    normalize_readable_text(&doc.formatted_text())
}

fn detect_preview_image_mime(bytes: &[u8], header_mime: &str) -> Option<String> {
    if bytes.starts_with(b"\x89PNG\r\n\x1a\n") {
        return Some("image/png".into());
    }
    if bytes.starts_with(&[0xFF, 0xD8, 0xFF]) {
        return Some("image/jpeg".into());
    }
    if bytes.starts_with(b"GIF87a") || bytes.starts_with(b"GIF89a") {
        return Some("image/gif".into());
    }
    if bytes.len() >= 12 && &bytes[0..4] == b"RIFF" && &bytes[8..12] == b"WEBP" {
        return Some("image/webp".into());
    }
    if header_mime.starts_with("image/") && imagesize::blob_size(bytes).is_ok() {
        return Some(header_mime.to_string());
    }
    None
}

fn is_inline_tracking_pixel(bytes: &[u8]) -> bool {
    match imagesize::blob_size(bytes) {
        Ok(size) => {
            size.width <= 2
                || size.height <= 2
                || (bytes.len() < 2048 && size.width.max(size.height) < 48)
        }
        Err(_) => bytes.len() < 128,
    }
}

pub(super) struct MailSendLease<'a>(&'a Mutex<Connection>, Uuid);

impl Drop for MailSendLease<'_> {
    fn drop(&mut self) {
        if let Ok(conn) = self.0.lock() {
            let _ = conn.execute(
                "UPDATE mail_processed_messages SET sending=0 WHERE message_id=?",
                [self.1.to_string()],
            );
        }
    }
}

pub(super) fn retire_pending(conn: &Connection, id: Uuid) -> Result<(), AiMailError> {
    conn.execute("UPDATE ai_proposals SET status='REJECTED', reviewed_at=?
        WHERE status='PENDING' AND trace_id=(SELECT trace_id FROM mail_processed_messages WHERE message_id=?)",
        params![Utc::now().to_rfc3339(), id.to_string()])?;
    Ok(())
}

impl AiMailService {
    pub fn ingest_raw_email(
        &self,
        raw_eml: &[u8],
        account_key: &str,
        message_key: &str,
    ) -> Result<IngestEmailOutcome, AiMailError> {
        self.store_email(raw_eml, account_key, message_key, None)
    }

    pub(super) fn store_email(
        &self,
        raw_eml: &[u8],
        account_key: &str,
        message_key: &str,
        received: Option<chrono::DateTime<chrono::FixedOffset>>,
    ) -> Result<IngestEmailOutcome, AiMailError> {
        let filter = match Uuid::parse_str(account_key) {
            Ok(id) => self.account_filter(id)?,
            Err(_) => self.get_filter_config()?,
        };
        let msg = crate::mail_text::headers(raw_eml)?;
        let sender = msg
            .from()
            .and_then(|f| f.first())
            .and_then(|a| a.address())
            .unwrap_or("unknown");
        let subject = msg.subject().unwrap_or("");
        let decision = filter.evaluate(sender, subject);
        let mut conn = self
            .conn
            .lock()
            .map_err(|_| AiMailError::Validation("mutex poisoned".into()))?;
        let tx = conn.transaction()?;
        let id = Uuid::now_v7().to_string();
        let imap_day = received.as_ref().map(|dt| dt.date_naive().to_string());
        let timestamp = received
            .map(|dt| dt.with_timezone(&Utc))
            .unwrap_or_else(Utc::now)
            .to_rfc3339();
        // When widening the window, restore the source without resetting an earlier
        // manual exclusion, attempt, successful trace or pending review.
        let changed = tx.execute(
            "INSERT INTO mail_processed_messages
                (message_id,account_id,message_key,subject,sender,filter_decision,processed_at,is_filtered,imap_day)
             VALUES (?1,?2,?3,?4,?5,?6,?7,?8,?9)
             ON CONFLICT(account_id,message_key) DO UPDATE SET
                subject=excluded.subject, sender=excluded.sender, processed_at=excluded.processed_at,
                imap_day=excluded.imap_day, expired=0
             WHERE excluded.imap_day IS NOT NULL AND (expired=1 OR imap_day IS NULL)",
            params![id, account_key, message_key, subject, crate::mime_pipeline::sender_label(&msg),
                serde_json::to_string(&decision)?, timestamp, !decision.should_process(), imap_day],
        )?;
        if changed > 0 {
            tx.execute(
                "INSERT OR REPLACE INTO mail_sources(message_id, mime)
                 SELECT message_id, ?3 FROM mail_processed_messages
                 WHERE account_id=?1 AND message_key=?2 AND (is_filtered=0 OR excluded_at IS NOT NULL)",
                params![account_key, message_key, raw_eml],
            )?;
        }
        // A replayed IMAP UID retains the original decision, even after rule edits.
        let outcome = tx.query_row(
            "SELECT message_id, is_filtered, filter_decision FROM mail_processed_messages
             WHERE account_id = ? AND message_key = ?",
            params![account_key, message_key],
            |r| {
                Ok(IngestEmailOutcome {
                    message_id: r.get(0)?,
                    is_filtered: r.get(1)?,
                    filter_decision: r.get(2)?,
                    trace_id: None,
                    proposals: vec![],
                    skipped_tracking_pixels: 0,
                    attached_file_count: 0,
                })
            },
        )?;
        tx.commit()?;
        Ok(outcome)
    }

    pub fn inbox_messages(&self) -> Result<Vec<InboxMessage>, AiMailError> {
        let conn = self
            .conn
            .lock()
            .map_err(|_| AiMailError::Validation("mutex poisoned".into()))?;
        let mut stmt = conn.prepare(
            "SELECT m.message_id, m.subject, m.sender, m.processed_at, m.trace_id, m.summary,
                    s.message_id IS NOT NULL, m.sending,
                    EXISTS(SELECT 1 FROM ai_invocation_logs l WHERE l.trace_id=m.trace_id), m.attempted
             FROM mail_processed_messages m LEFT JOIN mail_sources s ON m.message_id=s.message_id
             WHERE m.is_filtered=0 AND m.expired=0 ORDER BY m.processed_at DESC, m.rowid DESC",
        )?;
        let rows = stmt
            .query_map([], |r| {
                Ok(InboxMessage {
                    message_id: r.get(0)?,
                    subject: r.get(1)?,
                    sender: r.get(2)?,
                    processed_at: r.get(3)?,
                    trace_id: r.get(4)?,
                    summary: r.get(5)?,
                    has_source: r.get(6)?,
                    sending: r.get(7)?,
                    has_audit: r.get(8)?,
                    attempted: r.get(9)?,
                })
            })?
            .collect::<rusqlite::Result<Vec<_>>>()?;
        Ok(rows)
    }

    pub fn exclude_message(&self, id: Uuid) -> Result<(), AiMailError> {
        let mut conn = self
            .conn
            .lock()
            .map_err(|_| AiMailError::Validation("mutex poisoned".into()))?;
        let tx = conn.transaction()?;
        let changed = tx.execute(
            "UPDATE mail_processed_messages SET is_filtered=1, excluded_at=?
             WHERE message_id=? AND is_filtered=0 AND sending=0 AND expired=0",
            params![Utc::now().to_rfc3339(), id.to_string()],
        )?;
        if changed != 1 {
            return Err(AiMailError::Validation(
                "Message unavailable or being sent".into(),
            ));
        }
        tx.commit()?;
        Ok(())
    }

    pub fn restore_message(&self, id: Uuid) -> Result<(), AiMailError> {
        let conn = self
            .conn
            .lock()
            .map_err(|_| AiMailError::Validation("mutex poisoned".into()))?;
        // Only manual exclusions can be undone. Rule-filtered items never had a local MIME source.
        if conn.execute(
            "UPDATE mail_processed_messages SET is_filtered=0, excluded_at=NULL
            WHERE message_id=? AND excluded_at IS NOT NULL AND is_filtered=1 AND expired=0",
            [id.to_string()],
        )? == 0
        {
            return Err(AiMailError::Validation(
                "No manual exclusion to undo".into(),
            ));
        }
        Ok(())
    }

    pub(super) fn claim_message(
        &self,
        id: Uuid,
        retry: bool,
    ) -> Result<(MailSendLease<'_>, Vec<u8>, String), AiMailError> {
        let conn = self
            .conn
            .lock()
            .map_err(|_| AiMailError::Validation("mutex poisoned".into()))?;
        let tx = conn.unchecked_transaction()?;
        // The database predicate guards stale clients and concurrent batch/manual requests.
        let claimed = tx.execute(
            "UPDATE mail_processed_messages SET sending=1,attempted=1
             WHERE message_id=?1 AND expired=0 AND is_filtered=0 AND sending=0 AND attempted=?2
               AND EXISTS(SELECT 1 FROM mail_sources WHERE message_id=?1)",
            params![id.to_string(), retry],
        )?;
        if claimed == 0 {
            return Err(AiMailError::MessageUnavailable);
        }
        let (bytes, decision) = tx.query_row(
            "SELECT s.mime, m.filter_decision FROM mail_processed_messages m
             JOIN mail_sources s USING(message_id) WHERE m.message_id=?",
            [id.to_string()],
            |r| Ok((r.get(0)?, r.get(1)?)),
        )?;
        tx.commit()?;
        Ok((MailSendLease(&self.conn, id), bytes, decision))
    }

    pub fn message_content(&self, id: Uuid) -> Result<InboxMessageContent, AiMailError> {
        let (db_subject, raw_opt): (String, Option<Vec<u8>>) = {
            let conn = self
                .conn
                .lock()
                .map_err(|_| AiMailError::Validation("mutex poisoned".into()))?;
            conn.query_row(
                "SELECT m.subject, s.mime
                 FROM mail_processed_messages m
                 LEFT JOIN mail_sources s ON m.message_id = s.message_id
                 WHERE m.message_id = ?1 AND m.expired = 0",
                [id.to_string()],
                |r| Ok((r.get(0)?, r.get(1)?)),
            )
            .optional()?
            .ok_or_else(|| AiMailError::NotFound("message not found".into()))?
        };
        let raw_eml =
            raw_opt.ok_or_else(|| AiMailError::NotFound("message source unavailable".into()))?;

        let mut msg = crate::mail_text::parse(&raw_eml)?;
        crate::mail_text::repair_bodies(&mut msg);

        let subject = msg
            .subject()
            .filter(|s| !s.trim().is_empty())
            .map(str::to_string)
            .unwrap_or(db_subject);
        let sender = crate::mime_pipeline::sender_label(&msg);
        let to = format_address_list(msg.to());
        let cc = format_address_list(msg.cc());
        let date = msg.date().map(|d| d.to_rfc3339());

        let plain = msg
            .body_text(0)
            .map(|t| normalize_readable_text(&t))
            .unwrap_or_default();
        let html = msg
            .body_html(0)
            .map(|h| sanitize_html_for_preview(&h))
            .unwrap_or_default();

        let plain_compact: String = plain.split_whitespace().collect();
        let html_compact: String = html.split_whitespace().collect();
        let chosen = if plain_compact.is_empty() {
            html
        } else if html_compact.is_empty() {
            plain
        } else if html_compact.contains(&plain_compact)
            || html_compact.len() > plain_compact.len().saturating_mul(2)
        {
            html
        } else {
            plain
        };

        let mut is_truncated = false;
        let body_text = if chosen.chars().count() > MAX_BODY_CHARS {
            is_truncated = true;
            chosen.chars().take(MAX_BODY_CHARS).collect()
        } else {
            chosen
        };

        let mut attachments = Vec::new();
        for (index, part) in msg.attachments().enumerate() {
            let ct = part
                .content_type()
                .map(|c| match c.subtype() {
                    Some(sub) => format!("{}/{sub}", c.ctype()),
                    None => c.ctype().to_string(),
                })
                .unwrap_or_else(|| "application/octet-stream".into())
                .to_ascii_lowercase();
            let name = part.attachment_name().unwrap_or("attachment").to_string();
            let bytes = part.contents();
            let is_inline = part.content_id().is_some();
            let detected_image = detect_preview_image_mime(bytes, &ct);
            let is_image = detected_image.is_some();
            if is_inline && is_image && is_inline_tracking_pixel(bytes) {
                continue;
            }
            attachments.push(InboxMessageAttachment {
                index,
                name,
                mime_type: detected_image.unwrap_or(ct),
                byte_size: bytes.len(),
                is_inline,
                is_image,
            });
        }

        Ok(InboxMessageContent {
            message_id: id.to_string(),
            subject,
            sender,
            to,
            cc,
            date,
            body_text,
            is_truncated,
            attachments,
        })
    }

    pub fn message_attachment_bytes(
        &self,
        id: Uuid,
        index: usize,
    ) -> Result<(Vec<u8>, String, String), AiMailError> {
        let raw_opt: Option<Vec<u8>> = {
            let conn = self
                .conn
                .lock()
                .map_err(|_| AiMailError::Validation("mutex poisoned".into()))?;
            conn.query_row(
                "SELECT s.mime
                 FROM mail_processed_messages m
                 JOIN mail_sources s ON m.message_id = s.message_id
                 WHERE m.message_id = ?1 AND m.expired = 0",
                [id.to_string()],
                |r| r.get(0),
            )
            .optional()?
        };
        let raw_eml =
            raw_opt.ok_or_else(|| AiMailError::NotFound("message source unavailable".into()))?;
        let msg = crate::mail_text::parse(&raw_eml)?;
        let part = msg
            .attachments()
            .nth(index)
            .ok_or_else(|| AiMailError::NotFound("attachment not found".into()))?;
        let bytes = part.contents();
        if bytes.len() > MAX_ATTACHMENT_BYTES {
            return Err(AiMailError::Validation(
                "attachment exceeds preview size limit".into(),
            ));
        }
        let ct = part
            .content_type()
            .map(|c| match c.subtype() {
                Some(sub) => format!("{}/{sub}", c.ctype()),
                None => c.ctype().to_string(),
            })
            .unwrap_or_else(|| "application/octet-stream".into())
            .to_ascii_lowercase();
        let mime_type = detect_preview_image_mime(bytes, &ct).unwrap_or(ct);
        let name = part.attachment_name().unwrap_or("attachment").to_string();
        Ok((bytes.to_vec(), mime_type, name))
    }
}
