use std::path::PathBuf;
use std::sync::Mutex;
use std::time::Instant;

use base64::engine::general_purpose::STANDARD;
use base64::Engine;
use chrono::Utc;
use rusqlite::Connection;
use serde::de::DeserializeOwned;
use serde_json::{json, Value};
use uuid::Uuid;

use crate::audit_log::{
    record_ai_invocation, redact_secrets, AiFileRole, AiInvocationRecord, AiLoggedFile,
    AiMailError, AiSourceKind,
};
use crate::llm_presets::{LlmPresetKind, LlmProtocol, LlmProviderConfig, StructuredOutputMode};

const GEMINI_INLINE_LIMIT_BYTES: usize = 20 * 1024 * 1024;

#[derive(Debug, Clone)]
pub struct MultimodalAttachment {
    pub role: AiFileRole,
    pub original_name: String,
    pub mime_type: String,
    pub bytes: Vec<u8>,
    pub local_cache_path: PathBuf,
    pub sha256_hex: String,
}

#[derive(Debug, Clone)]
pub struct LlmStructuredRequest {
    pub source_kind: AiSourceKind,
    pub source_ref: String,
    pub system_prompt: String,
    pub user_prompt: String,
    pub schema_name: String,
    pub json_schema: Value,
    pub attachments: Vec<MultimodalAttachment>,
}

#[derive(Debug, Clone)]
pub struct AuditedLlmResult<T> {
    pub trace_id: Uuid,
    pub parsed: T,
    pub raw_response_body: String,
    pub reasoning_content: Option<String>,
    pub total_tokens: Option<u32>,
}

/// Converts standard JSON Schema objects into Gemini OpenAPI-subset `responseSchema`
/// (uppercasing `type` values and stripping `additionalProperties` / `$schema`).
fn to_gemini_response_schema(schema: &Value) -> Value {
    match schema {
        Value::Object(map) => {
            let mut out = serde_json::Map::new();
            for (k, v) in map {
                if k == "additionalProperties" || k == "$schema" {
                    continue;
                }
                if k == "type" {
                    if let Value::String(t) = v {
                        out.insert(k.clone(), Value::String(t.to_ascii_uppercase()));
                        continue;
                    }
                    if let Value::Array(arr) = v {
                        // Gemini OpenAPI schema uses nullable: true + first non-null type.
                        let mut nullable = false;
                        let mut first_type = None;
                        for item in arr {
                            if let Value::String(s) = item {
                                if s == "null" {
                                    nullable = true;
                                } else if first_type.is_none() {
                                    first_type = Some(s.to_ascii_uppercase());
                                }
                            }
                        }
                        if let Some(ft) = first_type {
                            out.insert("type".into(), Value::String(ft));
                        }
                        if nullable {
                            out.insert("nullable".into(), Value::Bool(true));
                        }
                        continue;
                    }
                }
                out.insert(k.clone(), to_gemini_response_schema(v));
            }
            Value::Object(out)
        }
        Value::Array(arr) => Value::Array(arr.iter().map(to_gemini_response_schema).collect()),
        other => other.clone(),
    }
}

fn ensure_json_keyword_and_schema(system_prompt: &str, schema: &Value) -> String {
    let mut out = system_prompt.to_string();
    if !out.to_ascii_lowercase().contains("json") {
        out.push_str("\nRespond strictly with valid JSON.");
    }
    out.push_str("\n\nExpected JSON schema:\n");
    out.push_str(&serde_json::to_string_pretty(schema).unwrap_or_default());
    out
}

/// Normalizes JSON Schema union `type` arrays (e.g. `["string", "null"]`) into a single
/// non-null string `type` so OpenAI-compatible providers whose parsers expect a string
/// (such as MiniMax) accept the schema without HTTP 400 errors.
pub fn normalize_openai_json_schema(schema: &Value) -> Value {
    match schema {
        Value::Object(map) => {
            let mut out = serde_json::Map::new();
            for (k, v) in map {
                if k == "type" {
                    if let Value::Array(arr) = v {
                        let first_non_null = arr
                            .iter()
                            .filter_map(Value::as_str)
                            .find(|s| *s != "null");
                        if let Some(t) = first_non_null {
                            out.insert(k.clone(), Value::String(t.to_string()));
                            continue;
                        }
                    }
                }
                out.insert(k.clone(), normalize_openai_json_schema(v));
            }
            Value::Object(out)
        }
        Value::Array(arr) => Value::Array(arr.iter().map(normalize_openai_json_schema).collect()),
        other => other.clone(),
    }
}

pub fn build_openai_chat_payload(
    config: &LlmProviderConfig,
    req: &LlmStructuredRequest,
) -> Value {
    let sys_text = match config.structured_output_mode {
        StructuredOutputMode::JsonObject | StructuredOutputMode::PromptOnly => {
            ensure_json_keyword_and_schema(&req.system_prompt, &req.json_schema)
        }
        StructuredOutputMode::JsonSchema => req.system_prompt.clone(),
    };

    let mut user_content: Vec<Value> = vec![json!({
        "type": "text",
        "text": req.user_prompt,
    })];
    for att in &req.attachments {
        if att.mime_type.starts_with("image/") {
            let b64 = STANDARD.encode(&att.bytes);
            user_content.push(json!({
                "type": "image_url",
                "image_url": {
                    "url": format!("data:{};base64,{b64}", att.mime_type)
                }
            }));
        }
    }

    let mut body = json!({
        "model": config.model_id,
        "messages": [
            { "role": "system", "content": sys_text },
            { "role": "user", "content": user_content }
        ],
    });

    match config.structured_output_mode {
        StructuredOutputMode::JsonSchema => {
            let normalized_schema = normalize_openai_json_schema(&req.json_schema);
            body["response_format"] = json!({
                "type": "json_schema",
                "json_schema": {
                    "name": req.schema_name,
                    "strict": false,
                    "schema": normalized_schema,
                }
            });
        }
        StructuredOutputMode::JsonObject => {
            body["response_format"] = json!({
                "type": "json_object"
            });
        }
        StructuredOutputMode::PromptOnly => {}
    }

    body
}

async fn attach_chat_pdf(
    http: &reqwest::Client, config: &LlmProviderConfig, key: &str,
    att: &MultimodalAttachment, payload: &mut Value,
) -> Result<Option<String>, AiMailError> {
    let parts = payload["messages"][1]["content"].as_array_mut()
        .ok_or_else(|| AiMailError::Validation("Expected multimodal message".into()))?;
    match config.preset {
        LlmPresetKind::DeepSeek => {
            // The Files API chooses the document parser before reading file bytes.
            let form = reqwest::multipart::Form::new()
                .text("purpose","rich_layout_recognition")
                .part("file",reqwest::multipart::Part::bytes(att.bytes.clone())
                    .file_name(att.original_name.clone()).mime_str("application/pdf")?);
            let url = format!("{}/files",config.base_url.trim_end_matches('/'));
            let resp = http.post(url).bearer_auth(key).multipart(form).send().await?;
            let status = resp.status();
            let body = resp.text().await?;
            if !status.is_success() {
                return Err(AiMailError::LlmHttp { status:status.as_u16(), body:redact_secrets(&body,&[key]) });
            }
            let file: Value = serde_json::from_str(&body)?;
            let id = file["id"].as_str().filter(|id| !id.is_empty() &&
                id.bytes().all(|c| c.is_ascii_alphanumeric() || matches!(c,b'-'|b'_')))
                .ok_or_else(||AiMailError::Validation("Missing or invalid DeepSeek file id".into()))?;
            parts.insert(0,json!({"type":"file","file_id":id}));
            return Ok(Some(id.to_owned()));
        }
        LlmPresetKind::Custom if config.supports_native_pdf => {
            parts.insert(0,json!({"type":"file","file":{"filename":att.original_name,
                "file_data":format!("data:application/pdf;base64,{}",STANDARD.encode(&att.bytes))}}));
        }
        _ => {
            use crate::pdf_pipeline::{PdfRasterizer, WinRtPdfRasterizer};
            // The vision endpoints accept image_url. Render the same canonical PDF,
            // including its text pages, without sending separate original attachments.
            let bytes=att.bytes.clone();
            let pages = tokio::task::spawn_blocking(move || WinRtPdfRasterizer.rasterize_pages_to_png(&bytes,1600))
                .await.map_err(|e| AiMailError::Pdf(e.to_string()))??;
            if pages.is_empty() {return Err(AiMailError::Pdf("Empty email document".into()));}
            for png in pages {
                if config.preset==LlmPresetKind::MiniMax && png.len()>10*1024*1024 {
                    return Err(AiMailError::Pdf("Rendered page exceeds MiniMax image limit".into()));
                }
                parts.push(json!({"type":"image_url","image_url":{
                    "url":format!("data:image/png;base64,{}",STANDARD.encode(png))
                }}));
            }
        }
    }
    if serde_json::to_vec(payload)?.len() > config.max_payload_bytes {
        return Err(AiMailError::Pdf("Document exceeds the provider request limit".into()));
    }
    Ok(None)
}

async fn upload_gemini_file(
    http: &reqwest::Client,
    config: &LlmProviderConfig,
    api_key: &str,
    att: &MultimodalAttachment,
) -> Result<String, AiMailError> {
    let base = config.base_url.trim_end_matches('/');
    let upload_url = if let Some(prefix) = base.strip_suffix("/v1beta") {
        format!("{prefix}/upload/v1beta/files")
    } else {
        format!("{base}/upload/v1beta/files")
    };
    let init = http.post(&upload_url)
        .header("x-goog-api-key", api_key)
        .header("X-Goog-Upload-Protocol", "resumable")
        .header("X-Goog-Upload-Command", "start")
        .header("X-Goog-Upload-Header-Content-Length", att.bytes.len())
        .header("X-Goog-Upload-Header-Content-Type", &att.mime_type)
        .json(&json!({"file":{"display_name":att.original_name}}))
        .send().await?.error_for_status()?;
    let session = init.headers().get("x-goog-upload-url")
        .and_then(|h| h.to_str().ok()).and_then(|s| url::Url::parse(s).ok())
        .filter(|s| s.origin() == init.url().origin())
        .ok_or_else(|| AiMailError::Validation("Invalid Gemini upload session".into()))?;
    let resp = http.post(session)
        .header("X-Goog-Upload-Offset", "0")
        .header("X-Goog-Upload-Command", "upload, finalize")
        .body(att.bytes.clone()).send().await.map_err(|e| e.without_url())?;
    let status = resp.status();
    let body = resp.text().await?;
    if !status.is_success() {
        return Err(AiMailError::LlmHttp {
            status: status.as_u16(),
            body: redact_secrets(&body, &[api_key]),
        });
    }
    let val: Value = serde_json::from_str(&body)?;
    val.pointer("/file/uri")
        .and_then(Value::as_str)
        .map(str::to_string)
        .ok_or_else(|| AiMailError::Validation("Gemini Files API response missing file.uri".into()))
}

fn strip_markdown_json_fence(raw: &str) -> &str {
    let mut trimmed = raw.trim();
    while let Some(after_open) = trimmed.strip_prefix("<think>") {
        if let Some(end_idx) = after_open.find("</think>") {
            trimmed = after_open[end_idx + "</think>".len()..].trim();
        } else {
            break;
        }
    }
    if let Some(after_open) = trimmed.strip_prefix("```json") {
        if let Some(inner) = after_open.strip_suffix("```") {
            return inner.trim();
        }
    }
    if let Some(after_open) = trimmed.strip_prefix("```") {
        if let Some(inner) = after_open.strip_suffix("```") {
            return inner.trim();
        }
    }
    trimmed
}

/// Calls a multimodal LLM (Gemini Native REST or OpenAI-compatible preset), validates the
/// JSON response against `T`, and ALWAYS persists a full redacted audit record (prompts,
/// file refs, HTTP status, token stats, raw response, reasoning trace, validation status)
/// into SQLite.
pub async fn invoke_audited_json<T: DeserializeOwned>(
    http: &reqwest::Client,
    conn: &Mutex<Connection>,
    config: &LlmProviderConfig,
    api_key: &str,
    req: &LlmStructuredRequest,
) -> Result<AuditedLlmResult<T>, AiMailError> {
    config.validate()?;

    let trace_id = Uuid::now_v7();
    let created_at = Utc::now();
    let started = Instant::now();
    let base = config.base_url.trim_end_matches('/');

    let (endpoint_url, effective_sys_prompt, http_result) = match config.protocol {
        LlmProtocol::GeminiNativeRest => {
            let url = format!("{base}/models/{}:generateContent", config.model_id);
            let mut parts: Vec<Value> = Vec::new();
            let mut remote_files = Vec::new();
            for att in &req.attachments {
                if att.bytes.len().div_ceil(3) * 4 + 32768 >= GEMINI_INLINE_LIMIT_BYTES {
                    let uri = upload_gemini_file(http, config, api_key, att).await?;
                    if let Some(name) = uri.strip_prefix(&format!("{base}/files/")).filter(|s|
                        !s.is_empty() && s.bytes().all(|b| b.is_ascii_alphanumeric() || matches!(b, b'-'|b'_'))) {
                        remote_files.push(name.to_owned());
                    }
                    parts.push(json!({
                        "fileData": {
                            "mimeType": att.mime_type,
                            "fileUri": uri
                        }
                    }));
                } else {
                    parts.push(json!({
                        "inlineData": {
                            "mimeType": att.mime_type,
                            "data": STANDARD.encode(&att.bytes)
                        }
                    }));
                }
            }
            parts.push(json!({ "text": req.user_prompt }));

            let payload = json!({
                "systemInstruction": {
                    "parts": [{ "text": req.system_prompt }]
                },
                "contents": [{
                    "role": "user",
                    "parts": parts
                }],
                "generationConfig": {
                    "responseMimeType": "application/json",
                    "responseSchema": to_gemini_response_schema(&req.json_schema),
                }
            });

            let res = http
                .post(&url)
                .header("x-goog-api-key", api_key)
                .json(&payload)
                .send()
                .await;
            for name in remote_files {
                let deleted = http.delete(format!("{base}/files/{name}")).header("x-goog-api-key", api_key)
                    .timeout(std::time::Duration::from_secs(8)).send().await;
                if !deleted.is_ok_and(|res|res.status().is_success()) {
                    tracing::warn!("Gemini temporary file cleanup failed");
                }
            }
            (url, req.system_prompt.clone(), res)
        }
        LlmProtocol::OpenAiCompatible => {
            let url = format!("{base}/chat/completions");
            let mut payload = build_openai_chat_payload(config, req);
            if config.preset == LlmPresetKind::MiniMax && req.source_kind == AiSourceKind::Email {
                // M4 Chat documents vision content. Include the schema in text for compatibility.
                payload.as_object_mut().unwrap().remove("response_format");
                payload["messages"][0]["content"] = Value::String(ensure_json_keyword_and_schema(&req.system_prompt, &req.json_schema));
            }
            let mut pdfs = req.attachments.iter().filter(|att| att.mime_type=="application/pdf");
            let remote_id = if let Some(pdf) = pdfs.next() {
                if pdfs.next().is_some() {
                    return Err(AiMailError::Validation("Expected one PDF per request".into()));
                }
                attach_chat_pdf(http,config,api_key,pdf,&mut payload).await?
            } else { None };
            let eff_sys = payload["messages"][0]["content"]
                .as_str()
                .unwrap_or(&req.system_prompt)
                .to_string();
            let mut builder = http.post(&url).json(&payload);
            if !api_key.trim().is_empty() {
                builder = builder.bearer_auth(api_key);
            }
            let response = builder.send().await;
            if let Some(id) = remote_id {
                let deleted = http.delete(format!("{base}/files/{id}")).bearer_auth(api_key)
                    .timeout(std::time::Duration::from_secs(8)).send().await;
                if !deleted.is_ok_and(|res|res.status().is_success()) {
                    tracing::warn!("DeepSeek temporary file cleanup failed");
                }
            }
            (url, eff_sys, response)
        }
    };

    // Persist the canonical document only after transport preparation succeeded.
    // A rejected upload, conversion failure or oversize request must leave no orphan PDF.
    if req.source_kind == AiSourceKind::Email {
        for att in &req.attachments {
            if att.mime_type == "application/pdf" {
                std::fs::write(&att.local_cache_path, &att.bytes)?;
            }
        }
    }
    let logged_files: Vec<AiLoggedFile> = req
        .attachments
        .iter()
        .enumerate()
        .map(|(idx, a)| AiLoggedFile {
            file_id: Uuid::now_v7(),
            trace_id,
            ordinal: idx,
            role: a.role,
            original_name: a.original_name.clone(),
            mime_type: a.mime_type.clone(),
            byte_size: a.bytes.len() as u64,
            sha256_hex: a.sha256_hex.clone(),
            local_cache_path: a.local_cache_path.to_string_lossy().to_string(),
        })
        .collect();

    let extra_secrets: Vec<&str> = if api_key.trim().is_empty() {
        vec![]
    } else {
        vec![api_key]
    };

    let (http_status, raw_response_body) = match http_result {
        Ok(resp) => {
            let st = resp.status().as_u16();
            let text = resp.text().await.unwrap_or_default();
            (Some(st), text)
        }
        Err(err) => {
            let latency_ms = started.elapsed().as_millis() as u64;
            let rec = AiInvocationRecord {
                trace_id,
                created_at,
                source_kind: req.source_kind,
                source_ref: req.source_ref.clone(),
                preset: format!("{:?}", config.preset),
                protocol: format!("{:?}", config.protocol),
                endpoint_url_redacted: endpoint_url,
                model_id: config.model_id.clone(),
                system_prompt: effective_sys_prompt,
                user_prompt: req.user_prompt.clone(),
                schema_json: serde_json::to_string_pretty(&req.json_schema).unwrap_or_default(),
                http_status: None,
                latency_ms,
                prompt_tokens: None,
                completion_tokens: None,
                total_tokens: None,
                raw_response_body: String::new(),
                extracted_content: None,
                reasoning_content: None,
                validation_status: "TRANSPORT_ERROR".into(),
                validation_error: Some(err.to_string()),
                files: logged_files,
                proposal_ids: vec![],
            };
            if let Ok(guard) = conn.lock() {
                let _ = record_ai_invocation(&guard, &rec, &extra_secrets);
            }
            return Err(AiMailError::Http(err));
        }
    };

    let latency_ms = started.elapsed().as_millis() as u64;
    let status_code = http_status.unwrap_or(0);

    if !(200..300).contains(&status_code) {
        let rec = AiInvocationRecord {
            trace_id,
            created_at,
            source_kind: req.source_kind,
            source_ref: req.source_ref.clone(),
            preset: format!("{:?}", config.preset),
            protocol: format!("{:?}", config.protocol),
            endpoint_url_redacted: endpoint_url,
            model_id: config.model_id.clone(),
            system_prompt: effective_sys_prompt,
            user_prompt: req.user_prompt.clone(),
            schema_json: serde_json::to_string_pretty(&req.json_schema).unwrap_or_default(),
            http_status,
            latency_ms,
            prompt_tokens: None,
            completion_tokens: None,
            total_tokens: None,
            raw_response_body: raw_response_body.clone(),
            extracted_content: None,
            reasoning_content: None,
            validation_status: "HTTP_ERROR".into(),
            validation_error: Some(format!("HTTP {status_code}")),
            files: logged_files,
            proposal_ids: vec![],
        };
        if let Ok(guard) = conn.lock() {
            record_ai_invocation(&guard, &rec, &extra_secrets)?;
        }
        return Err(AiMailError::LlmHttp {
            status: status_code,
            body: redact_secrets(&raw_response_body, &extra_secrets),
        });
    }

    let parsed_envelope: Result<Value, serde_json::Error> = serde_json::from_str(&raw_response_body);
    let (extracted_content, reasoning_content, prompt_tokens, completion_tokens, total_tokens) =
        match (&parsed_envelope, config.protocol) {
            (Ok(val), LlmProtocol::GeminiNativeRest) => {
                let text = val
                    .pointer("/candidates/0/content/parts")
                    .and_then(Value::as_array)
                    .map(|parts| {
                        parts
                            .iter()
                            .filter_map(|p| p.get("text").and_then(Value::as_str))
                            .collect::<Vec<_>>()
                            .join("\n")
                    });
                let pt = val
                    .pointer("/usageMetadata/promptTokenCount")
                    .and_then(Value::as_u64)
                    .map(|v| v as u32);
                let ct = val
                    .pointer("/usageMetadata/candidatesTokenCount")
                    .and_then(Value::as_u64)
                    .map(|v| v as u32);
                let tt = val
                    .pointer("/usageMetadata/totalTokenCount")
                    .and_then(Value::as_u64)
                    .map(|v| v as u32);
                (text, None, pt, ct, tt)
            }
            (Ok(val), LlmProtocol::OpenAiCompatible) => {
                let text = val
                    .pointer("/choices/0/message/content")
                    .and_then(Value::as_str)
                    .map(str::to_string);
                let reasoning = val
                    .pointer("/choices/0/message/reasoning_content")
                    .and_then(Value::as_str)
                    .map(str::to_string);
                let pt = val
                    .pointer("/usage/prompt_tokens")
                    .and_then(Value::as_u64)
                    .map(|v| v as u32);
                let ct = val
                    .pointer("/usage/completion_tokens")
                    .and_then(Value::as_u64)
                    .map(|v| v as u32);
                let tt = val
                    .pointer("/usage/total_tokens")
                    .and_then(Value::as_u64)
                    .map(|v| v as u32);
                (text, reasoning, pt, ct, tt)
            }
            (Err(_), _) => (None, None, None, None, None),
        };

    let decode_res: Result<T, String> = match extracted_content.as_deref() {
        Some(content) if !content.trim().is_empty() => {
            let cleaned = strip_markdown_json_fence(content);
            serde_json::from_str::<T>(cleaned).map_err(|e| format!("invalid schema JSON: {e}"))
        }
        _ => Err("response envelope missing model content text".into()),
    };

    let (validation_status, validation_error) = match &decode_res {
        Ok(_) => ("OK".to_string(), None),
        Err(msg) => ("SCHEMA_INVALID".to_string(), Some(msg.clone())),
    };

    let rec = AiInvocationRecord {
        trace_id,
        created_at,
        source_kind: req.source_kind,
        source_ref: req.source_ref.clone(),
        preset: format!("{:?}", config.preset),
        protocol: format!("{:?}", config.protocol),
        endpoint_url_redacted: endpoint_url,
        model_id: config.model_id.clone(),
        system_prompt: effective_sys_prompt,
        user_prompt: req.user_prompt.clone(),
        schema_json: serde_json::to_string_pretty(&req.json_schema).unwrap_or_default(),
        http_status,
        latency_ms,
        prompt_tokens,
        completion_tokens,
        total_tokens,
        raw_response_body: raw_response_body.clone(),
        extracted_content,
        reasoning_content: reasoning_content.clone(),
        validation_status,
        validation_error,
        files: logged_files,
        proposal_ids: vec![],
    };
    if let Ok(guard) = conn.lock() {
        record_ai_invocation(&guard, &rec, &extra_secrets)?;
    }

    match decode_res {
        Ok(parsed) => Ok(AuditedLlmResult {
            trace_id,
            parsed,
            raw_response_body,
            reasoning_content,
            total_tokens,
        }),
        Err(message) => Err(AiMailError::SchemaValidation { trace_id, message }),
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::llm_presets::{LlmPresetKind, RegionEndpoint};
    use crate::proposals::{calendar_pdf_extraction_json_schema, email_extraction_json_schema};

    fn assert_no_array_type_fields(val: &Value, path: &str) {
        match val {
            Value::Object(map) => {
                for (k, v) in map {
                    let child_path = format!("{path}.{k}");
                    if k == "type" {
                        assert!(
                            !v.is_array(),
                            "found array-typed JSON Schema 'type' at {child_path}: {v}"
                        );
                    }
                    assert_no_array_type_fields(v, &child_path);
                }
            }
            Value::Array(arr) => {
                for (idx, item) in arr.iter().enumerate() {
                    assert_no_array_type_fields(item, &format!("{path}[{idx}]"));
                }
            }
            _ => {}
        }
    }

    #[test]
    fn minimax_payload_normalizes_json_schema_types_and_disables_strict() {
        let cfg = LlmProviderConfig::from_preset(
            LlmPresetKind::MiniMax,
            RegionEndpoint::ChinaMainland,
        );

        let email_req = LlmStructuredRequest {
            source_kind: AiSourceKind::Email,
            source_ref: "sender@example.com: Test".into(),
            system_prompt: "Extract schedule.".into(),
            user_prompt: "Body".into(),
            schema_name: "email_schedule_proposals".into(),
            json_schema: email_extraction_json_schema(),
            attachments: vec![],
        };
        let email_body = build_openai_chat_payload(&cfg, &email_req);
        assert_eq!(email_body["response_format"]["json_schema"]["strict"], false);
        let email_schema = &email_body["response_format"]["json_schema"]["schema"];
        assert_no_array_type_fields(email_schema, "email_schema");
        assert_eq!(
            email_schema["properties"]["proposals"]["items"]["properties"]["start_time"]["type"],
            "string"
        );
        assert_eq!(
            email_schema["properties"]["proposals"]["items"]["properties"]["location"]["type"],
            "string"
        );

        let pdf_req = LlmStructuredRequest {
            source_kind: AiSourceKind::AcademicCalendarPdf,
            source_ref: "calendar.pdf".into(),
            system_prompt: "Extract rules.".into(),
            user_prompt: "PDF".into(),
            schema_name: "academic_calendar_rules".into(),
            json_schema: calendar_pdf_extraction_json_schema(),
            attachments: vec![],
        };
        let pdf_body = build_openai_chat_payload(&cfg, &pdf_req);
        assert_eq!(pdf_body["response_format"]["json_schema"]["strict"], false);
        let pdf_schema = &pdf_body["response_format"]["json_schema"]["schema"];
        assert_no_array_type_fields(pdf_schema, "pdf_schema");
        assert_eq!(
            pdf_schema["properties"]["rules"]["items"]["properties"]["follows_weekday"]["type"],
            "string"
        );
        assert_eq!(
            pdf_schema["properties"]["rules"]["items"]["properties"]["week_override"]["type"],
            "integer"
        );
        assert_eq!(
            pdf_schema["properties"]["rules"]["items"]["properties"]["replace_original"]["type"],
            "boolean"
        );
    }

    #[test]
    fn strip_markdown_json_fence_removes_think_block_and_fences() {
        let raw = "<think>analyzing email...</think>\n```json\n{\"a\":1}\n```";
        assert_eq!(strip_markdown_json_fence(raw), "{\"a\":1}");
    }
}
