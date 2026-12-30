use std::collections::{HashMap, HashSet};
use std::fs;
use std::path::Path;
use std::time::Duration;

use base64::engine::general_purpose::STANDARD;
use base64::Engine;
use dom_query::Document;
use mail_parser::MimeHeaders;
use sync_engine::sha256_hex;
use uuid::Uuid;

use crate::audit_log::{AiFileRole, AiMailError};
use crate::llm_client::MultimodalAttachment;
use crate::llm_presets::EmailMultimodalPolicy;

#[derive(Debug, Clone)]
pub struct PreparedMultimodalEmail {
    pub message_id: Option<String>,
    pub sender: String,
    pub subject: String,
    pub date_header: Option<String>,
    pub body_text: String,
    pub attachments: Vec<MultimodalAttachment>,
    pub skipped_tracking_pixels: usize,
    pub skipped_failed_downloads: usize,
}

fn cache_bytes_to_disk(
    cache_dir: &Path,
    role: AiFileRole,
    original_name: &str,
    mime_type: &str,
    bytes: Vec<u8>,
) -> Result<MultimodalAttachment, AiMailError> {
    fs::create_dir_all(cache_dir)?;
    let sha = sha256_hex(&bytes);
    let ext = mime_to_ext(mime_type, original_name);
    let fname = format!("{}_{}.{}", Uuid::now_v7().simple(), &sha[..8], ext);
    let full_path = cache_dir.join(fname);
    fs::write(&full_path, &bytes)?;
    Ok(MultimodalAttachment {
        role,
        original_name: original_name.to_string(),
        mime_type: mime_type.to_string(),
        bytes,
        local_cache_path: full_path,
        sha256_hex: sha,
    })
}

pub(crate) fn sender_label(msg: &mail_parser::Message<'_>) -> String {
    msg
        .from()
        .and_then(|f| f.first())
        .map(|addr| match (addr.name(), addr.address()) {
            (Some(n), Some(a)) => format!("{n} <{a}>"),
            (None, Some(a)) => a.to_string(),
            (Some(n), None) => n.to_string(),
            (None, None) => "unknown".into(),
        })
        .unwrap_or_else(|| "unknown".into())
}

fn mime_to_ext(mime: &str, fallback_name: &str) -> String {
    match mime.to_ascii_lowercase().as_str() {
        "image/png" => "png".into(),
        "image/jpeg" | "image/jpg" => "jpg".into(),
        "image/gif" => "gif".into(),
        "image/webp" => "webp".into(),
        "application/pdf" => "pdf".into(),
        _ => Path::new(fallback_name)
            .extension()
            .and_then(|e| e.to_str())
            .unwrap_or("bin")
            .to_ascii_lowercase(),
    }
}

fn detect_image_mime(bytes: &[u8], header_mime: Option<&str>) -> Option<String> {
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
    header_mime
        .filter(|m| m.to_ascii_lowercase().starts_with("image/"))
        .map(|m| m.split(';').next().unwrap_or(m).trim().to_ascii_lowercase())
}

fn sanitize_html_and_collect_img_srcs(html: &str) -> (String, Vec<String>) {
    let doc = Document::from(html);
    for sel in ["script", "style", "head", "noscript"] {
        doc.select(sel).remove();
    }

    let mut srcs = Vec::new();
    let imgs = doc.select("img");
    for (idx, img) in imgs.iter().enumerate() {
        if let Some(src) = img.attr("src") {
            let trimmed = src.trim().to_string();
            if !trimmed.is_empty() {
                srcs.push(trimmed);
                let marker = format!(" [Inline Image #{}] ", idx + 1);
                img.replace_with_html(marker.as_str());
            }
        }
    }

    let text = doc.formatted_text().to_string();
    let compact = text
        .lines()
        .map(str::trim)
        .filter(|l| !l.is_empty())
        .collect::<Vec<_>>()
        .join("\n");
    (compact, srcs)
}

async fn read_limited(mut response: reqwest::Response, limit: usize) -> Option<Vec<u8>> {
    if response.content_length().is_some_and(|len|len > limit as u64) { return None; }
    let mut bytes = Vec::new();
    while let Some(chunk) = response.chunk().await.ok()? {
        if chunk.len() > limit - bytes.len() { return None; }
        bytes.extend_from_slice(&chunk);
    }
    Some(bytes)
}

fn is_tracking_pixel(bytes: &[u8], policy: &EmailMultimodalPolicy) -> bool {
    // A small, compressed timetable can be under 2 KiB. Prefer real dimensions.
    match imagesize::blob_size(bytes) {
        Ok(size) => size.width <= 2 || size.height <= 2 ||
            (bytes.len() < policy.min_tracking_pixel_bytes && size.width.max(size.height) < 48),
        Err(_) => bytes.len() < policy.min_tracking_pixel_bytes,
    }
}

fn parse_data_uri(uri: &str) -> Option<(String, Vec<u8>)> {
    let rest = uri.strip_prefix("data:")?;
    let (meta, data) = rest.split_once(',')?;
    let mime = meta.split(';').next()?.trim().to_ascii_lowercase();
    if meta.contains(";base64") {
        let decoded = STANDARD.decode(data.trim()).ok()?;
        Some((mime, decoded))
    } else {
        None
    }
}

/// Parses an RFC 5322 email using `mail-parser`, extracts cleaned MIME text, resolves `cid:`
/// inline images, downloads external HTML `<img src="https://...">` inline images to local
/// cache (skipping tracking pixels), and returns a unified multimodal payload containing
/// MIME text AND all inline images simultaneously.
pub async fn prepare_multimodal_email(
    raw_eml: &[u8],
    policy: &EmailMultimodalPolicy,
    cache_dir: &Path,
    http: &reqwest::Client,
) -> Result<PreparedMultimodalEmail, AiMailError> {
    let mut msg = crate::mail_text::parse(raw_eml)?;
    crate::mail_text::repair_bodies(&mut msg);

    let sender = sender_label(&msg);
    let subject = msg.subject().unwrap_or("(No Subject)").to_string();
    let date_header = msg.date().map(|d| d.to_rfc3339());
    let message_id = msg.message_id().map(str::to_string);

    // Index MIME parts with Content-ID for `cid:` lookup.
    let mut cid_map: HashMap<String, (String, String, Vec<u8>)> = HashMap::new();
    let mut standalone_images: Vec<(String, String, Vec<u8>)> = Vec::new();
    let mut pdf_attachments: Vec<(String, Vec<u8>)> = Vec::new();
    let mut used_cids: HashSet<String> = HashSet::new();

    for part in msg.attachments() {
        let ct = part
            .content_type()
            .map(|c| match c.subtype() {
                Some(sub) => format!("{}/{sub}", c.ctype()),
                None => c.ctype().to_string(),
            })
            .unwrap_or_else(|| "application/octet-stream".into())
            .to_ascii_lowercase();
        let name = part
            .attachment_name()
            .unwrap_or("attachment")
            .to_string();
        let bytes = part.contents().to_vec();

        if let Some(cid) = part.content_id() {
            let norm = cid.trim().trim_start_matches('<').trim_end_matches('>').to_ascii_lowercase();
            cid_map.insert(norm, (name.clone(), ct.clone(), bytes.clone()));
        }

        if ct == "application/pdf" || name.to_ascii_lowercase().ends_with(".pdf") {
            pdf_attachments.push((name, bytes));
        } else if ct.starts_with("image/") && part.content_id().is_none() {
            standalone_images.push((name, ct, bytes));
        }
    }

    let plain_text = msg.body_text(0).map(|t| t.trim().to_string()).unwrap_or_default();
    let (html_text, img_srcs) = msg
        .body_html(0)
        .map(|h| sanitize_html_and_collect_img_srcs(&h))
        .unwrap_or_default();

    let mut attachments: Vec<MultimodalAttachment> = Vec::new();
    let mut skipped_tracking_pixels = 0usize;
    let mut skipped_failed_downloads = 0usize;
    let mut seen_urls: HashSet<String> = HashSet::new();

    let deadline = tokio::time::Instant::now() + Duration::from_secs(25);
    for src in img_srcs {
        if attachments.len() >= policy.max_inline_images {
            break;
        }
        if let Some(cid_raw) = src.strip_prefix("cid:").or_else(|| src.strip_prefix("CID:")) {
            if !policy.extract_cid_inline_images {
                continue;
            }
            let norm = cid_raw.trim().trim_start_matches('<').trim_end_matches('>').to_ascii_lowercase();
            if let Some((name, mime, bytes)) = cid_map.remove(&norm) {
                used_cids.insert(norm);
                if is_tracking_pixel(&bytes, policy) {
                    skipped_tracking_pixels += 1;
                    continue;
                }
                if bytes.len() <= policy.max_single_image_bytes {
                    let final_mime = detect_image_mime(&bytes, Some(&mime)).unwrap_or(mime);
                    attachments.push(cache_bytes_to_disk(
                        cache_dir,
                        AiFileRole::EmailCidImage,
                        &name,
                        &final_mime,
                        bytes,
                    )?);
                }
            }
        } else if src.starts_with("https://") || src.starts_with("http://") {
            if !policy.download_external_inline_images || !seen_urls.insert(src.clone()) {
                continue;
            }
            let remaining = deadline.saturating_duration_since(tokio::time::Instant::now());
            if remaining.is_zero() || seen_urls.len() > policy.max_inline_images {
                skipped_failed_downloads += 1;
                continue;
            }
            let resp = http
                .get(&src)
                .timeout(remaining.min(Duration::from_secs(10)))
                .send()
                .await;
            match resp {
                Ok(r) if r.status().is_success() => {
                    let header_ct = r
                        .headers()
                        .get(reqwest::header::CONTENT_TYPE)
                        .and_then(|v| v.to_str().ok())
                        .map(str::to_string);
                    match read_limited(r, policy.max_single_image_bytes).await {
                        Some(bytes) => {
                            if is_tracking_pixel(&bytes, policy) {
                                skipped_tracking_pixels += 1;
                                continue;
                            }
                            if bytes.len() > policy.max_single_image_bytes {
                                skipped_failed_downloads += 1;
                                continue;
                            }
                            if let Some(mime) = detect_image_mime(&bytes, header_ct.as_deref()) {
                                let name = url::Url::parse(&src)
                                    .ok()
                                    .and_then(|u| {
                                        u.path_segments()
                                            .and_then(|mut s| s.next_back())
                                            .filter(|s| !s.is_empty())
                                            .map(str::to_string)
                                    })
                                    .unwrap_or_else(|| "inline_remote_image".into());
                                attachments.push(cache_bytes_to_disk(
                                    cache_dir,
                                    AiFileRole::EmailExternalImage,
                                    &name,
                                    &mime,
                                    bytes,
                                )?);
                            } else {
                                skipped_failed_downloads += 1;
                            }
                        }
                        None => skipped_failed_downloads += 1,
                    }
                }
                _ => skipped_failed_downloads += 1,
            }
        } else if src.starts_with("data:image/") {
            if let Some((mime, bytes)) = parse_data_uri(&src) {
                if is_tracking_pixel(&bytes, policy) {
                    skipped_tracking_pixels += 1;
                    continue;
                }
                if bytes.len() <= policy.max_single_image_bytes {
                    attachments.push(cache_bytes_to_disk(
                        cache_dir,
                        AiFileRole::EmailCidImage,
                        "inline_data_uri",
                        &mime,
                        bytes,
                    )?);
                }
            }
        }
    }

    // Include any unreferenced inline MIME image parts that weren't referenced via `cid:` in HTML.
    if policy.extract_cid_inline_images {
        for (cid, (name, mime, bytes)) in cid_map {
            if attachments.len() >= policy.max_inline_images {
                break;
            }
            if used_cids.contains(&cid) || !mime.starts_with("image/") {
                continue;
            }
            if is_tracking_pixel(&bytes, policy) {
                skipped_tracking_pixels += 1;
                continue;
            }
            if bytes.len() <= policy.max_single_image_bytes {
                let final_mime = detect_image_mime(&bytes, Some(&mime)).unwrap_or(mime);
                attachments.push(cache_bytes_to_disk(
                    cache_dir,
                    AiFileRole::EmailCidImage,
                    &name,
                    &final_mime,
                    bytes,
                )?);
            }
        }
    }

    for (name, mime, bytes) in standalone_images {
        if attachments.len() >= policy.max_inline_images {
            break;
        }
        if !is_tracking_pixel(&bytes, policy)
            && bytes.len() <= policy.max_single_image_bytes
        {
            let final_mime = detect_image_mime(&bytes, Some(&mime)).unwrap_or(mime);
            attachments.push(cache_bytes_to_disk(
                cache_dir,
                AiFileRole::EmailAttachmentImage,
                &name,
                &final_mime,
                bytes,
            )?);
        }
    }

    for (name, bytes) in pdf_attachments {
        attachments.push(cache_bytes_to_disk(
            cache_dir,
            AiFileRole::EmailPdfAttachment,
            &name,
            "application/pdf",
            bytes,
        )?);
    }

    // Do not let an unsupported logo or a broken remote image block the entire message.
    attachments.retain(|a| {
        if a.mime_type == "application/pdf" || (matches!(a.mime_type.as_str(),
            "image/png"|"image/jpeg"|"image/jpg"|"image/gif"|"image/webp") && imagesize::blob_size(&a.bytes).is_ok()) {
            true
        } else {
            skipped_failed_downloads += 1;
            false
        }
    });

    // Mail clients may supply a plain-text alternative containing only a link.
    // Keep the formatted HTML table rows in that case. Avoid duplicating equal bodies.
    let plain = plain_text.split_whitespace().collect::<String>();
    let html = html_text.split_whitespace().collect::<String>();
    let body_text = if html.is_empty() || plain.contains(&html) {
        plain_text
    } else if plain.is_empty() || html.contains(&plain) {
        html_text
    } else {
        format!("{plain_text}\n\nHTML alternative\n{html_text}")
    };

    Ok(PreparedMultimodalEmail {
        message_id,
        sender,
        subject,
        date_header,
        body_text,
        attachments,
        skipped_tracking_pixels,
        skipped_failed_downloads,
    })
}
