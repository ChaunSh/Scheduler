use std::collections::HashMap;
use std::env;
use std::fs;
use std::path::PathBuf;

use anyhow::{bail, Context, Result};
use chrono::{NaiveDate, Utc};
use rusqlite::Connection;
use schedule_core::canvas_ics::list_canvas_deadlines;
use schedule_core::{
    set_canvas_deadline_completed, sync_canvas_feed, HkustSisParser, Semester, SisScheduleParser,
};
use win_ai_mail::imap_client::{ImapClient, ImapConfig, ImapTlsMode};
use win_ai_mail::oauth_m365::{run_interactive_browser_login, M365OAuthConfig, THUNDERBIRD_CLIENT_ID};
use win_ai_mail::self_test::{run_generic_imap_self_test, run_m365_oauth_xoauth2_self_test};
use win_ai_mail::{SecretStore, WindowsCredentialStore};

fn parse_flags(args: &[String]) -> (HashMap<String, String>, Vec<String>) {
    let mut kv = HashMap::new();
    let mut flags = Vec::new();
    let mut i = 0;
    while i < args.len() {
        if let Some(key) = args[i].strip_prefix("--") {
            if i + 1 < args.len() && !args[i + 1].starts_with("--") {
                kv.insert(key.to_string(), args[i + 1].clone());
                i += 2;
                continue;
            }
            flags.push(key.to_string());
        }
        i += 1;
    }
    (kv, flags)
}

#[tokio::main]
async fn main() -> Result<()> {
    let args: Vec<String> = env::args().collect();
    let Some(subcmd) = args.get(1).map(String::as_str) else {
        print_usage();
        bail!("missing subcommand");
    };
    let (kv, flags) = parse_flags(&args[2..]);
    let has_flag = |name: &str| flags.iter().any(|f| f == name);

    match subcmd {
        "m365-oauth" => {
            if has_flag("self-test") {
                let report = run_m365_oauth_xoauth2_self_test().await?;
                println!("[PASS] {}", report.name);
                for line in report.details {
                    println!("  - {line}");
                }
                return Ok(());
            }
            let email = kv
                .get("email")
                .context("--email is required (or pass --self-test)")?;
            let cfg = M365OAuthConfig {
                client_id: kv
                    .get("client-id")
                    .cloned()
                    .unwrap_or_else(|| THUNDERBIRD_CLIENT_ID.to_string()),
                tenant: kv.get("tenant").cloned().unwrap_or_else(|| "common".into()),
                redirect_uri: kv
                    .get("redirect-uri")
                    .cloned()
                    .unwrap_or_else(|| "http://localhost:0".into()),
                ..M365OAuthConfig::default()
            };
            let tokens = run_interactive_browser_login(&cfg, Some(email), 180).await?;
            let store = WindowsCredentialStore;
            if let Some(rt) = &tokens.refresh_token {
                store.set_secret("Scheduler.M365.RefreshToken", email, rt)?;
            }
            let mut client = ImapClient::connect(&ImapConfig {
                host: "outlook.office365.com".into(),
                port: 993,
                tls_mode: ImapTlsMode::ImplicitTls,
                send_client_id: false,
            })
            .await?;
            client
                .authenticate_xoauth2(email, &tokens.access_token)
                .await?;
            let summary = client.examine_mailbox("INBOX").await?;
            let uids = client.uid_search_all().await?;
            let tail: Vec<u32> = uids.into_iter().rev().take(5).collect();
            let headers = client.uid_fetch_headers(&tail).await?;
            client.logout().await?;
            println!(
                "{}",
                serde_json::to_string_pretty(&serde_json::json!({
                    "mailbox": summary.mailbox,
                    "exists": summary.exists,
                    "latest_headers": headers,
                }))?
            );
        }
        "generic-imap" => {
            if has_flag("self-test") {
                let report = run_generic_imap_self_test().await?;
                println!("[PASS] {}", report.name);
                for line in report.details {
                    println!("  - {line}");
                }
                return Ok(());
            }
            let host = kv
                .get("host")
                .context("--host is required (or pass --self-test)")?;
            let user = kv.get("user").context("--user is required")?;
            let port: u16 = kv
                .get("port")
                .and_then(|s| s.parse().ok())
                .unwrap_or(if has_flag("starttls") { 143 } else { 993 });
            let password = env::var("SCHEDULER_IMAP_PASSWORD")
                .context("set SCHEDULER_IMAP_PASSWORD environment variable")?;
            let mut client = ImapClient::connect(&ImapConfig {
                host: host.clone(),
                port,
                tls_mode: if has_flag("starttls") {
                    ImapTlsMode::StartTls
                } else {
                    ImapTlsMode::ImplicitTls
                },
                send_client_id: has_flag("send-id"),
            })
            .await?;
            if has_flag("send-id") {
                client.send_client_id("Scheduler", "0.1.0").await?;
            }
            client.login(user, &password).await?;
            let summary = client.examine_mailbox("INBOX").await?;
            let uids = client.uid_search_all().await?;
            let tail: Vec<u32> = uids.into_iter().rev().take(5).collect();
            let headers = client.uid_fetch_headers(&tail).await?;
            client.logout().await?;
            println!(
                "{}",
                serde_json::to_string_pretty(&serde_json::json!({
                    "host": host,
                    "mailbox": summary.mailbox,
                    "exists": summary.exists,
                    "latest_headers": headers,
                }))?
            );
        }
        "canvas-ics" => {
            let ics_v1 = if let Some(path) = kv.get("file") {
                fs::read_to_string(path).with_context(|| format!("read {path}"))?
            } else if let Some(url) = kv.get("url") {
                reqwest::get(url).await?.text().await?
            } else {
                bail!("pass --file <path> or --url <https_url>");
            };

            let conn = Connection::open_in_memory()?;
            let t0 = Utc::now();
            let first = sync_canvas_feed(&conn, &ics_v1, chrono_tz::Asia::Hong_Kong, t0)?;
            let mut deadlines = list_canvas_deadlines(&conn)?;
            if let Some(first_item) = deadlines.first() {
                set_canvas_deadline_completed(&conn, first_item.id, true, t0)?;
            }
            let second = sync_canvas_feed(&conn, &ics_v1, chrono_tz::Asia::Hong_Kong, t0)?;
            let update_report = if let Some(update_path) = kv.get("update-file") {
                let ics_v2 = fs::read_to_string(update_path)
                    .with_context(|| format!("read {update_path}"))?;
                Some(sync_canvas_feed(&conn, &ics_v2, chrono_tz::Asia::Hong_Kong, t0)?)
            } else {
                None
            };
            deadlines = list_canvas_deadlines(&conn)?;
            println!(
                "{}",
                serde_json::to_string_pretty(&serde_json::json!({
                    "first_sync": first,
                    "idempotent_resync": second,
                    "update_sync": update_report,
                    "completed_preserved_count": deadlines.iter().filter(|d| d.is_completed).count(),
                    "total_rows": deadlines.len(),
                }))?
            );
        }
        "sis-parse" => {
            let path = PathBuf::from(kv.get("file").context("--file is required")?);
            let raw = fs::read_to_string(&path).with_context(|| format!("read {}", path.display()))?;
            let start = kv
                .get("semester-start")
                .map(|s| NaiveDate::parse_from_str(s, "%Y-%m-%d"))
                .transpose()?
                .unwrap_or_else(|| NaiveDate::from_ymd_opt(2026, 9, 1).unwrap());
            let end = kv
                .get("semester-end")
                .map(|s| NaiveDate::parse_from_str(s, "%Y-%m-%d"))
                .transpose()?
                .unwrap_or_else(|| NaiveDate::from_ymd_opt(2026, 12, 5).unwrap());
            let sem = Semester::new("CLI Term", start, end)?;
            let preview = HkustSisParser.parse(&raw, &sem)?;
            println!("{}", serde_json::to_string_pretty(&preview)?);
        }
        _ => {
            print_usage();
            bail!("unknown subcommand: {subcmd}");
        }
    }

    Ok(())
}

fn print_usage() {
    eprintln!(
        "Usage: m0_poc <subcommand> [options]\n\
         Subcommands:\n\
         \t m365-oauth --self-test | --email <addr> [--client-id <id>] [--tenant <t>] [--redirect-uri <uri>]\n\
         \t generic-imap --self-test | --host <h> --user <u> [--port <p>] [--starttls] [--send-id]\n\
         \t canvas-ics --file <path> [--update-file <path>] | --url <https_url>\n\
         \t sis-parse --file <path> [--semester-start YYYY-MM-DD] [--semester-end YYYY-MM-DD]"
    );
}
