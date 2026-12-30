use std::collections::HashMap;
use std::sync::Mutex;

use thiserror::Error;

#[derive(Debug, Error)]
pub enum SecretStoreError {
    #[error("credential store error: {0}")]
    Backend(String),
}

/// Abstract secret storage (DPAPI / Windows Credential Manager in production).
/// Secrets MUST NEVER be persisted in plaintext SQLite columns or config files.
pub trait SecretStore: Send + Sync {
    fn set_secret(&self, service: &str, account: &str, secret: &str)
        -> Result<(), SecretStoreError>;
    fn get_secret(&self, service: &str, account: &str) -> Result<Option<String>, SecretStoreError>;
    fn delete_secret(&self, service: &str, account: &str) -> Result<(), SecretStoreError>;
}

const CHUNK_PREFIX: &str = "__SCHEDULER_CRED_CHUNKS_V1__:";
/// Safely under Windows Credential Manager's 2560-byte (1280 UTF-16 code unit) blob limit.
const MAX_SINGLE_UTF16_UNITS: usize = 900;

fn chunk_account_name(account: &str, idx: usize) -> String {
    format!("{account}::chunk::{idx}")
}

fn parse_chunk_manifest(val: &str) -> Option<usize> {
    val.strip_prefix(CHUNK_PREFIX)
        .and_then(|rest| rest.trim().parse::<usize>().ok())
        .filter(|&n| n > 0)
}

fn split_utf16_safe_chunks(secret: &str, max_utf16_units: usize) -> Vec<&str> {
    if secret.is_empty() {
        return Vec::new();
    }
    let mut chunks = Vec::new();
    let mut start = 0;
    let mut units = 0;
    for (byte_idx, ch) in secret.char_indices() {
        let ch_units = ch.len_utf16();
        if units > 0 && units + ch_units > max_utf16_units {
            chunks.push(&secret[start..byte_idx]);
            start = byte_idx;
            units = 0;
        }
        units += ch_units;
    }
    if start < secret.len() {
        chunks.push(&secret[start..]);
    }
    chunks
}

fn set_chunked_secret(
    raw: &impl SecretStore,
    service: &str,
    account: &str,
    secret: &str,
) -> Result<(), SecretStoreError> {
    let old_chunk_count = raw
        .get_secret(service, account)?
        .as_deref()
        .and_then(parse_chunk_manifest)
        .unwrap_or(0);

    let needs_chunking =
        secret.encode_utf16().count() > MAX_SINGLE_UTF16_UNITS || secret.starts_with(CHUNK_PREFIX);

    if needs_chunking {
        let chunks = split_utf16_safe_chunks(secret, MAX_SINGLE_UTF16_UNITS);
        for (idx, chunk) in chunks.iter().enumerate() {
            raw.set_secret(service, &chunk_account_name(account, idx), chunk)?;
        }
        let manifest = format!("{CHUNK_PREFIX}{}", chunks.len());
        raw.set_secret(service, account, &manifest)?;
        for idx in chunks.len()..old_chunk_count {
            let _ = raw.delete_secret(service, &chunk_account_name(account, idx));
        }
    } else {
        raw.set_secret(service, account, secret)?;
        for idx in 0..old_chunk_count {
            let _ = raw.delete_secret(service, &chunk_account_name(account, idx));
        }
    }
    Ok(())
}

fn get_chunked_secret(
    raw: &impl SecretStore,
    service: &str,
    account: &str,
) -> Result<Option<String>, SecretStoreError> {
    let Some(primary) = raw.get_secret(service, account)? else {
        return Ok(None);
    };
    let Some(chunk_count) = parse_chunk_manifest(&primary) else {
        return Ok(Some(primary));
    };
    let mut full = String::new();
    for idx in 0..chunk_count {
        let chunk_name = chunk_account_name(account, idx);
        let chunk = raw.get_secret(service, &chunk_name)?.ok_or_else(|| {
            SecretStoreError::Backend(format!(
                "missing credential chunk {idx}/{chunk_count} for {account}"
            ))
        })?;
        full.push_str(&chunk);
    }
    Ok(Some(full))
}

fn delete_chunked_secret(
    raw: &impl SecretStore,
    service: &str,
    account: &str,
) -> Result<(), SecretStoreError> {
    if let Ok(Some(primary)) = raw.get_secret(service, account) {
        if let Some(chunk_count) = parse_chunk_manifest(&primary) {
            for idx in 0..chunk_count {
                let _ = raw.delete_secret(service, &chunk_account_name(account, idx));
            }
        }
    }
    raw.delete_secret(service, account)
}

#[derive(Debug, Default)]
struct WindowsRawCredentialStore;

impl SecretStore for WindowsRawCredentialStore {
    fn set_secret(
        &self,
        service: &str,
        account: &str,
        secret: &str,
    ) -> Result<(), SecretStoreError> {
        let entry = keyring::Entry::new(service, account)
            .map_err(|e| SecretStoreError::Backend(e.to_string()))?;
        entry
            .set_password(secret)
            .map_err(|e| SecretStoreError::Backend(e.to_string()))
    }

    fn get_secret(&self, service: &str, account: &str) -> Result<Option<String>, SecretStoreError> {
        let entry = keyring::Entry::new(service, account)
            .map_err(|e| SecretStoreError::Backend(e.to_string()))?;
        match entry.get_password() {
            Ok(pw) => Ok(Some(pw)),
            Err(keyring::Error::NoEntry) => Ok(None),
            Err(e) => Err(SecretStoreError::Backend(e.to_string())),
        }
    }

    fn delete_secret(&self, service: &str, account: &str) -> Result<(), SecretStoreError> {
        let entry = keyring::Entry::new(service, account)
            .map_err(|e| SecretStoreError::Backend(e.to_string()))?;
        match entry.delete_credential() {
            Ok(()) | Err(keyring::Error::NoEntry) => Ok(()),
            Err(e) => Err(SecretStoreError::Backend(e.to_string())),
        }
    }
}

#[derive(Debug, Default)]
pub struct WindowsCredentialStore;

impl SecretStore for WindowsCredentialStore {
    fn set_secret(
        &self,
        service: &str,
        account: &str,
        secret: &str,
    ) -> Result<(), SecretStoreError> {
        set_chunked_secret(&WindowsRawCredentialStore, service, account, secret)
    }

    fn get_secret(&self, service: &str, account: &str) -> Result<Option<String>, SecretStoreError> {
        get_chunked_secret(&WindowsRawCredentialStore, service, account)
    }

    fn delete_secret(&self, service: &str, account: &str) -> Result<(), SecretStoreError> {
        delete_chunked_secret(&WindowsRawCredentialStore, service, account)
    }
}

#[derive(Debug, Default)]
pub struct InMemorySecretStore {
    inner: Mutex<HashMap<(String, String), String>>,
}

impl SecretStore for InMemorySecretStore {
    fn set_secret(
        &self,
        service: &str,
        account: &str,
        secret: &str,
    ) -> Result<(), SecretStoreError> {
        let mut guard = self
            .inner
            .lock()
            .map_err(|_| SecretStoreError::Backend("mutex poisoned".into()))?;
        guard.insert((service.to_string(), account.to_string()), secret.to_string());
        Ok(())
    }

    fn get_secret(&self, service: &str, account: &str) -> Result<Option<String>, SecretStoreError> {
        let guard = self
            .inner
            .lock()
            .map_err(|_| SecretStoreError::Backend("mutex poisoned".into()))?;
        Ok(guard
            .get(&(service.to_string(), account.to_string()))
            .cloned())
    }

    fn delete_secret(&self, service: &str, account: &str) -> Result<(), SecretStoreError> {
        let mut guard = self
            .inner
            .lock()
            .map_err(|_| SecretStoreError::Backend("mutex poisoned".into()))?;
        guard.remove(&(service.to_string(), account.to_string()));
        Ok(())
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    /// Enforces Windows Credential Manager's 2560-byte (1280 UTF-16 code unit) blob limit.
    #[derive(Default)]
    struct LimitedRawStore {
        inner: InMemorySecretStore,
    }

    impl LimitedRawStore {
        fn len(&self) -> usize {
            self.inner.inner.lock().unwrap().len()
        }
    }

    impl SecretStore for LimitedRawStore {
        fn set_secret(
            &self,
            service: &str,
            account: &str,
            secret: &str,
        ) -> Result<(), SecretStoreError> {
            let units = secret.encode_utf16().count();
            if units > 1280 {
                return Err(SecretStoreError::Backend(
                    "Attribute 'password encoded as UTF-16' is longer than platform limit of 2560 chars"
                        .into(),
                ));
            }
            self.inner.set_secret(service, account, secret)
        }

        fn get_secret(
            &self,
            service: &str,
            account: &str,
        ) -> Result<Option<String>, SecretStoreError> {
            self.inner.get_secret(service, account)
        }

        fn delete_secret(&self, service: &str, account: &str) -> Result<(), SecretStoreError> {
            self.inner.delete_secret(service, account)
        }
    }

    #[test]
    fn chunked_store_roundtrips_long_ascii_and_unicode_and_cleans_up() {
        let raw = LimitedRawStore::default();
        let svc = "Scheduler.Mail.Secret";
        let acc = "acct-1";

        // 1. Long ~4000-char M365 refresh token
        let token_4k: String = (0..4000)
            .map(|i| char::from(b'a' + (i % 26) as u8))
            .collect();
        set_chunked_secret(&raw, svc, acc, &token_4k).unwrap();
        assert_eq!(get_chunked_secret(&raw, svc, acc).unwrap().as_deref(), Some(token_4k.as_str()));
        assert_eq!(raw.len(), 6); // 1 manifest + 5 chunks of 900

        // 2. Shrink to a smaller chunked secret -> stale chunks cleaned up
        let token_2k: String = "x".repeat(2000);
        set_chunked_secret(&raw, svc, acc, &token_2k).unwrap();
        assert_eq!(get_chunked_secret(&raw, svc, acc).unwrap().as_deref(), Some(token_2k.as_str()));
        assert_eq!(raw.len(), 4); // 1 manifest + 3 chunks

        // 3. Multi-byte Unicode / CJK / emoji (surrogate pairs) across chunk boundary
        let unicode_secret: String = "你好世界🚀".repeat(500);
        assert!(unicode_secret.encode_utf16().count() > 1280);
        set_chunked_secret(&raw, svc, acc, &unicode_secret).unwrap();
        assert_eq!(
            get_chunked_secret(&raw, svc, acc).unwrap().as_deref(),
            Some(unicode_secret.as_str())
        );

        // 4. Overwrite with short secret -> stores directly and removes all chunks
        set_chunked_secret(&raw, svc, acc, "short-secret").unwrap();
        assert_eq!(get_chunked_secret(&raw, svc, acc).unwrap().as_deref(), Some("short-secret"));
        assert_eq!(raw.len(), 1);

        // 5. Legacy secret starting with prefix is still round-tripped safely
        let prefixed = format!("{CHUNK_PREFIX}not-a-manifest");
        set_chunked_secret(&raw, svc, acc, &prefixed).unwrap();
        assert_eq!(get_chunked_secret(&raw, svc, acc).unwrap().as_deref(), Some(prefixed.as_str()));
        assert!(raw.len() >= 2);

        // 6. Delete removes manifest and all chunks
        delete_chunked_secret(&raw, svc, acc).unwrap();
        assert_eq!(get_chunked_secret(&raw, svc, acc).unwrap(), None);
        assert_eq!(raw.len(), 0);

        // 7. Legacy unchunked short secret reads transparently
        raw.set_secret(svc, acc, "legacy-pw").unwrap();
        assert_eq!(get_chunked_secret(&raw, svc, acc).unwrap().as_deref(), Some("legacy-pw"));
    }
}
