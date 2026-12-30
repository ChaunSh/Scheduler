//! Temporary Windows authority and Android share on loopback. Synthetic data only.
//! No GUI, discovery, persistent grants, system credential store or real calendar.
use android_ffi::{AndroidScheduleEngine, FfiExamUpsertRequest};
use chrono::{Duration, Utc};
use schedule_core::{PersonalEvent, ScheduleRepository};
use serde_json::{json, Value};
use std::{
    error::Error,
    io::{self, BufRead},
    sync::Arc,
};
use sync_engine::{DeviceRole, EntityKind, LanSyncHttpClient, PairRequest};
use tokio::runtime::Runtime;
use uuid::Uuid;
use win_ai_mail::{AiMailService, InMemorySecretStore};
use win_daemon::{spawn_daemon_servers_with_services, DaemonHandle};

type Result<T> = std::result::Result<T, Box<dyn Error>>;
struct Ticket {
    ep: String,
    pin: String,
    code: String,
}
impl Ticket {
    fn print(&self, name: &str) {
        println!(
            "{} {}",
            name,
            json!({
                "endpoints":[self.ep], "fp":self.pin,"code":self.code,"role":"display"
            })
        );
    }
    fn redeem(self, rt: &Runtime) -> Result<LanSyncHttpClient> {
        let req = PairRequest {
            device_id: "desk-test".into(),
            device_name: "Test screen".into(),
            expected_role: Some(DeviceRole::Display),
            expected_server_id: None,
            pairing_code: self.code,
        };
        let (client, response) = rt.block_on(LanSyncHttpClient::pair_with_pin(
            &self.ep,
            &req,
            Some(self.pin),
        ))?;
        assert_eq!(response.role, DeviceRole::Display);
        rt.block_on(client.ping())?;
        Ok(client)
    }
}

fn issue(s: &DaemonHandle, role: DeviceRole) -> Result<Ticket> {
    let ep = s.lan_addr.to_string();
    let pin = s.cert_fingerprint_sha256.clone();
    let ticket = s.state.authority.lock().unwrap().pairing().issue(
        role,
        300,
        vec![ep.clone()],
        &pin,
        Utc::now(),
    )?;
    Ok(Ticket {
        ep,
        pin,
        code: ticket.pairing_code_6digit,
    })
}
fn share(phone: &AndroidScheduleEngine) -> Result<Ticket> {
    phone.stop_display_share()?;
    phone.start_display_share("127.0.0.1".into())?;
    let s = phone.display_share_status()?;
    Ok(Ticket {
        ep: s.endpoint.ok_or("no phone endpoint")?,
        pin: s.fingerprint.ok_or("no pin")?,
        code: s.code.ok_or("no phone ticket")?,
    })
}

fn check_pages(rt: &Runtime, client: &LanSyncHttpClient, kind: &str) -> Result<Vec<Value>> {
    let mut token = None::<String>;
    let mut items = vec![];
    let mut days = 0;
    for n in 1..=32 {
        let bytes =
            rt.block_on(client.display_agenda_limited("UTC", None, token.as_deref(), Some(2048)))?;
        assert!(bytes.len() <= 2048);
        let body: Value = serde_json::from_slice(&bytes)?;
        assert_eq!(body["source"]["kind"], kind);
        for d in body["days"].as_array().unwrap() {
            if d["offset"] == 0 {
                days += 1;
            }
            items.extend_from_slice(d["items"].as_array().unwrap());
        }
        token = body["next"].as_str().map(str::to_owned);
        if token.is_none() {
            assert_eq!(days, 8);
            assert!(n > 1);
            println!("{kind} OK: {n} pages / {days} days / {} items", items.len());
            return Ok(items);
        }
    }
    Err("unexpected pagination loop".into())
}

fn main() -> Result<()> {
    let check = match std::env::args().nth(1).as_deref() {
        Some("--check") => true,
        None => false,
        _ => return Err("expected --check or no arguments".into()),
    };
    let rt = Runtime::new()?;
    let tmp = tempfile::tempdir()?;
    let ai = AiMailService::open_in_memory(
        tmp.path().to_owned(),
        Arc::new(InMemorySecretStore::default()),
    )?;
    let bind = "127.0.0.1:0".parse()?;
    let mut server = Some(rt.block_on(spawn_daemon_servers_with_services(
        ScheduleRepository::open_in_memory()?,
        ai,
        bind,
        bind,
        false,
    ))?);
    let pc = server.as_ref().unwrap();
    let phone = AndroidScheduleEngine::open_in_memory("lab-android".into())?;
    let t = issue(pc, DeviceRole::Sync)?;
    phone.pair_verified(t.ep, t.code, "Lab Android".into(), Some(t.pin))?;
    let now = Utc::now();
    let day = now.date_naive() + Duration::days(1);
    for i in 1..=16 {
        let event = PersonalEvent {
            id: Uuid::from_u128(i),
            semester_id: None,
            title: format!("联调日程 {i}"),
            location: Some("教学楼 A".into()),
            notes: None,
            color_hex: None,
            start_date: Some(day),
            is_all_day: false,
            start_time: Some("17:00:00".parse()?),
            end_time: Some("18:00:00".parse()?),
            recurrence: None,
            skip_on_holiday: false,
            allow_cross_semester: false,
            reminders_minutes: vec![],
            rev: 1,
            updated_at: now,
            deleted_at: None,
        };
        pc.state.authority.lock().unwrap().upsert_authoritative(
            EntityKind::PersonalEvent,
            event.id,
            &serde_json::to_string(&event)?,
            now,
        )?;
    }
    phone.sync_now()?;
    let w = issue(pc, DeviceRole::Display)?;
    let a = share(&phone)?;
    if check {
        let wc = w.redeem(&rt)?;
        let ac = a.redeem(&rt)?;
        let first = check_pages(&rt, &wc, "windows")?;
        assert_eq!(first.len(), 16);
        assert_eq!(first, check_pages(&rt, &ac, "android")?);
        pc.state.authority.lock().unwrap().delete_authoritative(
            EntityKind::PersonalEvent,
            Uuid::from_u128(1),
            Utc::now(),
        )?;
        assert_eq!(check_pages(&rt, &wc, "windows")?.len(), 15);
        rt.block_on(server.take().unwrap().shutdown());
        assert_eq!(check_pages(&rt, &ac, "android")?, first);
        phone.revoke_display("desk-test".into())?;
        assert!(matches!(
            rt.block_on(ac.ping()),
            Err(sync_engine::SyncError::Unauthorized)
        ));
        println!("Offline phone + independent revocation OK");
    } else {
        println!("Loopback only. Synthetic event date {day}. One-use tickets, 300 s. Do not log.");
        w.print("windows");
        a.print("android");
        println!("pc | phone | stop | delete | sync | edit | revoke-pc ID | revoke-phone ID | offline | quit");
        let mut deleted = 0;
        for line in io::stdin().lock().lines() {
            let line = line?;
            let words: Vec<_> = line.split_whitespace().collect();
            match (words.as_slice(), server.as_ref()) {
                (["quit"], _) => break,
                (["pc"], Some(s)) => issue(s, DeviceRole::Display)?.print("windows"),
                (["phone"], _) => share(&phone)?.print("android"),
                (["stop"], _) => phone.stop_display_share()?,
                (["sync"], Some(_)) => {
                    phone.sync_now()?;
                }
                (["offline"], Some(_)) => rt.block_on(server.take().unwrap().shutdown()),
                (["delete"], Some(s)) if deleted < 16 => {
                    deleted += 1;
                    s.state.authority.lock().unwrap().delete_authoritative(
                        EntityKind::PersonalEvent,
                        Uuid::from_u128(deleted),
                        Utc::now(),
                    )?;
                }
                (["revoke-pc", id], Some(s)) if *id != "lab-android" => {
                    s.state
                        .authority
                        .lock()
                        .unwrap()
                        .pairing()
                        .revoke(id, Utc::now())?;
                }
                (["revoke-phone", id], _) => phone.revoke_display((*id).into())?,
                (["edit"], _) => {
                    phone.upsert_exam_form(FfiExamUpsertRequest {
                        id: None,
                        course_id: None,
                        title: "手机本地考试".into(),
                        exam_kind: None,
                        exam_date_iso: day.to_string(),
                        start_time: "09:00".into(),
                        end_time: "10:00".into(),
                        location: None,
                        seat: None,
                        notes: None,
                        reminders_minutes: vec![],
                    })?;
                }
                _ => {
                    println!("Unavailable command or PC stopped");
                    continue;
                }
            }
            println!("OK");
        }
    }
    phone.stop_display_share()?;
    if let Some(s) = server {
        rt.block_on(s.shutdown());
    }
    Ok(())
}
