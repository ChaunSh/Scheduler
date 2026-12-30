//! Local grants, shared by the Windows authority and the phone's display server.
use chrono::{DateTime, Duration, Utc};
use rusqlite::{params, Connection, OptionalExtension};

use crate::protocol::{
    compute_pairing_hmac_sha256, generate_6digit_code, generate_random_hex_token, sha256_hex,
    DeviceRole, PairRequest, PairResponse, PairedDeviceInfo, PairingTicketInfo, SyncError,
};

pub struct PairingStore<'a> {
    conn: &'a Connection,
    source_id: &'a str,
}

impl DeviceRole {
    fn name(self) -> &'static str {
        match self {
            Self::Sync => "sync",
            Self::Display => "display",
        }
    }
    fn parse(raw: &str) -> Result<Self, SyncError> {
        match raw {
            "sync" => Ok(Self::Sync),
            "display" => Ok(Self::Display),
            _ => Err(SyncError::Unauthorized),
        }
    }
}

fn parse_time(raw: &str) -> Result<DateTime<Utc>, SyncError> {
    raw.parse().map_err(|_| SyncError::Unauthorized)
}

impl<'a> PairingStore<'a> {
    pub fn new(conn: &'a Connection, source_id: &'a str) -> Self {
        Self { conn, source_id }
    }

    pub fn issue(
        &self,
        role: DeviceRole,
        ttl_secs: i64,
        host_endpoints: Vec<String>,
        fingerprint: &str,
        now: DateTime<Utc>,
    ) -> Result<PairingTicketInfo, SyncError> {
        let expires_at = now + Duration::seconds(ttl_secs);
        // A new QR supersedes the previous one, including when switching roles.
        let tx = self.conn.unchecked_transaction()?;
        let code = loop {
            let code = generate_6digit_code();
            if !tx
                .prepare("SELECT 1 FROM pairing_tickets WHERE code=?1")?
                .exists([&code])?
            {
                break code;
            }
        };
        tx.execute("DELETE FROM pairing_tickets", [])?;
        tx.execute(
            "INSERT INTO pairing_tickets(code,expires_at,role) VALUES (?1,?2,?3)",
            params![code, expires_at.to_rfc3339(), role.name()],
        )?;
        tx.commit()?;
        Ok(PairingTicketInfo {
            role,
            pairing_code_6digit: code,
            host_endpoints,
            cert_fingerprint_sha256: fingerprint.into(),
            expires_at,
        })
    }

    pub fn redeem(
        &self,
        req: &PairRequest,
        fingerprint: &str,
        now: DateTime<Utc>,
    ) -> Result<PairResponse, SyncError> {
        let tx = self.conn.unchecked_transaction()?;
        let code = req.pairing_code.trim();
        let row:Option<(String,i64,String)> = tx.query_row(
            "SELECT expires_at,failed_attempts,role FROM pairing_tickets WHERE code=?1 AND consumed=0",
            [code], |r| Ok((r.get(0)?,r.get(1)?,r.get(2)?))).optional()?;
        let Some((expires, attempts, role)) = row else {
            let limited = tx.prepare("SELECT 1 FROM pairing_tickets WHERE consumed=0 AND failed_attempts>=5 AND julianday(expires_at)>julianday(?1)")?.exists([now.to_rfc3339()])?;
            tx.execute("UPDATE pairing_tickets SET failed_attempts=failed_attempts+1 WHERE consumed=0 AND failed_attempts<5", [])?;
            tx.commit()?;
            return Err(if limited {
                SyncError::RateLimited
            } else {
                SyncError::Unauthorized
            });
        };
        if attempts >= 5 {
            return Err(SyncError::RateLimited);
        }
        if parse_time(&expires)? <= now
            || req.device_id.is_empty()
            || req.device_id.len() > 128
            || !req
                .device_id
                .bytes()
                .all(|c| c.is_ascii_alphanumeric() || b"-_.".contains(&c))
            || matches!(req.device_id.as_str(), "." | "..")
            || req.device_id == self.source_id
            || req.device_name.trim().is_empty()
            || req.device_name.chars().count() > 128
            || req.device_name.chars().any(char::is_control)
        {
            return Err(SyncError::Unauthorized);
        }
        let role = DeviceRole::parse(&role)?;
        // Check before consuming the ticket or changing the existing grant.
        if req.expected_role.is_some_and(|wanted| wanted != role)
            || req.expected_server_id.as_deref().is_some_and(|id| id != self.source_id)
        {
            return Err(SyncError::InvalidEndpoint("pairing target mismatch".into()));
        }
        let device_token = generate_random_hex_token();
        // A display must never replace a phone grant, even if it supplies that phone's ID.
        let inserted = tx.execute(
            "INSERT INTO paired_devices(device_id,device_name,token_sha256,paired_at,last_seen_at,role)
             VALUES (?1,?2,?3,?4,?4,?5)
             ON CONFLICT(device_id) DO UPDATE SET device_name=excluded.device_name,
                 token_sha256=excluded.token_sha256, paired_at=excluded.paired_at,
                 last_seen_at=excluded.last_seen_at, revoked_at=NULL
             WHERE paired_devices.role=excluded.role",
            params![req.device_id,req.device_name,sha256_hex(device_token.as_bytes()),now.to_rfc3339(),role.name()])?;
        if inserted != 1 {
            return Err(SyncError::Unauthorized);
        }
        tx.execute(
            "UPDATE pairing_tickets SET consumed=1 WHERE code=?1",
            [code],
        )?;
        tx.commit()?;
        Ok(PairResponse {
            role,
            server_device_id: self.source_id.into(),
            hmac_proof_hex: compute_pairing_hmac_sha256(code, fingerprint, &device_token),
            device_token,
            cert_fingerprint_sha256: fingerprint.into(),
        })
    }

    pub fn authenticate(
        &self,
        token: &str,
        now: DateTime<Utc>,
    ) -> Result<PairedDeviceInfo, SyncError> {
        let row:Option<(String,String,String,String)>=self.conn.query_row(
            "UPDATE paired_devices SET last_seen_at=?1 WHERE token_sha256=?2 AND revoked_at IS NULL
             RETURNING device_id, device_name, paired_at, role",
            params![now.to_rfc3339(),sha256_hex(token.trim().as_bytes())],
            |r|Ok((r.get(0)?,r.get(1)?,r.get(2)?,r.get(3)?))).optional()?;
        let (device_id, device_name, paired_at, role) = row.ok_or(SyncError::Unauthorized)?;
        Ok(PairedDeviceInfo {
            device_id,
            device_name,
            role: DeviceRole::parse(&role)?,
            paired_at: parse_time(&paired_at)?,
            last_seen_at: Some(now),
            revoked_at: None,
        })
    }

    pub fn list(&self) -> Result<Vec<PairedDeviceInfo>, SyncError> {
        let mut stmt=self.conn.prepare("SELECT device_id, device_name, role, paired_at, last_seen_at, revoked_at FROM paired_devices ORDER BY paired_at DESC")?;
        let mut rows = stmt.query([])?;
        let mut devices = Vec::new();
        while let Some(r) = rows.next()? {
            devices.push(PairedDeviceInfo {
                device_id: r.get(0)?,
                device_name: r.get(1)?,
                role: DeviceRole::parse(&r.get::<_, String>(2)?)?,
                paired_at: parse_time(&r.get::<_, String>(3)?)?,
                last_seen_at: r
                    .get::<_, Option<String>>(4)?
                    .as_deref()
                    .map(parse_time)
                    .transpose()?,
                revoked_at: r
                    .get::<_, Option<String>>(5)?
                    .as_deref()
                    .map(parse_time)
                    .transpose()?,
            });
        }
        Ok(devices)
    }

    pub fn revoke(&self, id: &str, now: DateTime<Utc>) -> Result<(), SyncError> {
        let count = self.conn.execute(
            "UPDATE paired_devices SET revoked_at=?1 WHERE device_id=?2 AND revoked_at IS NULL",
            params![now.to_rfc3339(), id],
        )?;
        if count == 0 {
            return Err(SyncError::NotFound(format!("device {id}")));
        }
        Ok(())
    }
}
