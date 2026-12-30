use std::collections::HashSet;

use chrono::NaiveDate;

use super::*;

/// Inclusive local calendar window. SEARCH SINCE and INTERNALDATE both use
/// the date part of the server's timestamp without converting it to UTC.
pub(super) fn first_day(today: NaiveDate, days: u32) -> Result<NaiveDate, AiMailError> {
    if !(1..=3650).contains(&days) {
        return Err(AiMailError::Validation(
            "Mail days must be between 1 and 3650".into(),
        ));
    }
    Ok(today - chrono::Duration::days(i64::from(days - 1)))
}

impl AiMailService {
    pub(crate) async fn receive_window(
        &self,
        mut client: ImapClient,
        account: &str,
        mailbox: &str,
        last_uid: u32,
        since: NaiveDate,
    ) -> Result<SyncMailOutcome, AiMailError> {
        client.examine_mailbox("INBOX").await?;
        // Searching the whole window also finds missed or newly eligible older UIDs.
        // Never silently fall back to SEARCH ALL on a server error.
        let found = client.uid_search_since(since).await?;
        let max_uid = found.iter().copied().max().unwrap_or(0).max(last_uid);
        let total = found.len();
        let missing = self.missing_uids(account, found)?;
        self.log_mail_sync(
            LogLevel::Info,
            &format!(
                "INBOX since {since}, {} of {total} to fetch for {}",
                missing.len(),
                mailbox
            ),
        );
        let mut passed_filter = 0;
        let mut skipped_filter = 0;
        let mut skipped_invalid = 0;
        // Bound peak memory to one FETCH. Each committed UID is resumable after interruption.
        for chunk in missing.chunks(crate::imap_client::IMAP_FETCH_CHUNK_SIZE) {
            for msg in client.uid_fetch_rfc822(chunk).await? {
                let received = msg
                    .received
                    .unwrap_or_else(|| chrono::Local::now().fixed_offset());
                if received.date_naive() < since {
                    continue;
                }
                match self.store_email(
                    &msg.rfc822_bytes,
                    account,
                    &format!("uid:{}", msg.uid),
                    Some(received),
                ) {
                    Ok(out) if out.is_filtered => skipped_filter += 1,
                    Ok(_) => passed_filter += 1,
                    Err(AiMailError::Mime(_)) => skipped_invalid += 1,
                    Err(e) => return Err(e),
                }
            }
        }
        let _ = client.logout().await;
        self.finish_window(account, since, max_uid)?;
        self.log_mail_sync(LogLevel::Info, &format!(
            "sync_complete for {} since {since}, received={passed_filter}, filtered={skipped_filter}, invalid={skipped_invalid}",
            mailbox));
        Ok(SyncMailOutcome {
            scanned_messages: passed_filter + skipped_filter + skipped_invalid,
            passed_filter,
            skipped_filter,
            created_proposals: 0,
            new_last_uid: max_uid,
        })
    }

    pub(super) fn missing_uids(
        &self,
        account: &str,
        mut found: Vec<u32>,
    ) -> Result<Vec<u32>, AiMailError> {
        let conn = self
            .conn
            .lock()
            .map_err(|_| AiMailError::Validation("mutex poisoned".into()))?;
        let mut stmt = conn.prepare(
            "SELECT message_key FROM mail_processed_messages
             WHERE account_id=? AND expired=0 AND imap_day IS NOT NULL",
        )?;
        let mut known = HashSet::<u32>::new();
        for key in stmt.query_map([account], |row| row.get::<_, String>(0))? {
            if let Some(uid) = key?
                .strip_prefix("uid:")
                .and_then(|v| v.parse::<u32>().ok())
            {
                known.insert(uid);
            }
        }
        found.retain(|u| *u > 0 && !known.contains(u));
        found.sort_unstable_by(|a, b| b.cmp(a));
        found.dedup();
        Ok(found)
    }

    /// Expire local IMAP copies only. Keep the identity, filter and review
    /// state so widening the window cannot resubmit mail or undo exclusions.
    pub(super) fn finish_window(
        &self,
        account: &str,
        since: NaiveDate,
        max_uid: u32,
    ) -> Result<(), AiMailError> {
        let mut conn = self
            .conn
            .lock()
            .map_err(|_| AiMailError::Validation("mutex poisoned".into()))?;
        let tx = conn.transaction()?;
        tx.execute(
            "UPDATE mail_processed_messages SET expired=1,subject='',sender='',summary=''
             WHERE account_id=? AND message_key LIKE 'uid:%' AND expired=0 AND sending=0
               AND COALESCE(imap_day,substr(processed_at,1,10)) < ?",
            params![account, since.to_string()],
        )?;
        tx.execute(
            "DELETE FROM mail_sources WHERE message_id IN
            (SELECT message_id FROM mail_processed_messages WHERE account_id=? AND expired=1)",
            [account],
        )?;
        tx.execute(
            "UPDATE mail_accounts SET last_uid=? WHERE id=?",
            params![max_uid, account],
        )?;
        tx.commit()?;
        Ok(())
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::InMemorySecretStore;

    #[test]
    fn full_window_backfill_expiry_and_retry_state() {
        let today = NaiveDate::from_ymd_opt(2026, 12, 24).unwrap();
        assert_eq!(first_day(today, 1).unwrap(), today);
        assert!(first_day(today, 0).is_err());
        assert!(first_day(today, 3651).is_err());
        let tmp = tempfile::tempdir().unwrap();
        let service =
            AiMailService::open_in_memory(tmp.path(), Arc::new(InMemorySecretStore::default()))
                .unwrap();
        let raw = b"From: lab@example.org\r\nSubject: Results\r\n\r\nHello";
        let old = chrono::DateTime::parse_from_rfc3339("2026-12-22T23:50:00-08:00").unwrap();
        let recent = chrono::DateTime::parse_from_rfc3339("2026-12-23T00:10:00+08:00").unwrap();
        let first = service.store_email(raw, "a", "uid:1", Some(old)).unwrap();
        let id = Uuid::parse_str(&first.message_id).unwrap();
        let lease = service.claim_message(id, false).unwrap();
        assert!(service.claim_message(id, true).is_err());
        drop(lease);
        assert!(service.claim_message(id, false).is_err());
        service
            .store_email(raw, "a", "uid:35", Some(recent))
            .unwrap();
        service.store_email(raw, "b", "uid:3", Some(old)).unwrap();
        service.ingest_raw_email(raw, "a", "eml:manual").unwrap();
        let mut search: Vec<_> = (1..=120).collect();
        search.extend([0, 2, 2, 101]);
        let todo = service.missing_uids("a", search).unwrap();
        assert_eq!(todo.len(), 118);
        assert!(todo.contains(&2) && todo.contains(&120) && !todo.contains(&35));
        service
            .finish_window("a", first_day(today, 2).unwrap(), 120)
            .unwrap();
        assert_eq!(service.inbox_messages().unwrap().len(), 3);
        assert!(service.claim_message(id, true).is_err());
        assert_eq!(service.missing_uids("a", vec![35, 1]).unwrap(), vec![1]);
        let restored = service.store_email(raw, "a", "uid:1", Some(old)).unwrap();
        assert_eq!(restored.message_id, first.message_id);
        assert!(service.claim_message(id, false).is_err());
        assert!(service.claim_message(id, true).is_ok());
        assert_eq!(service.inbox_messages().unwrap().len(), 4);
    }
}
