use crate::audit_log::AiMailError;
use encoding_rs::{Encoding, BIG5, GB18030, UTF_8, WINDOWS_1252};
use mail_parser::{Message, MessageParser, MimeHeaders, PartType};
use std::borrow::Cow;

fn best_effort<'a>(bytes: &'a [u8], hint: Option<&'static Encoding>) -> Option<Cow<'a, str>> {
    if let Ok(text) = std::str::from_utf8(bytes) {
        return Some(Cow::Borrowed(text.trim_start_matches('\u{feff}')));
    }
    let sniffed = Encoding::for_bom(bytes).map(|(enc, _)| enc).or(hint);
    if let Some(enc) = sniffed.filter(|enc| *enc != UTF_8) {
        let (s, _, bad) = enc.decode(bytes);
        if !bad {
            return Some(s);
        }
    }
    // A wrong declaration is common on older Chinese mailers. Never accept
    // a fallback that introduces replacement characters.
    for enc in [GB18030, BIG5, WINDOWS_1252] {
        let (s, _, bad) = enc.decode(bytes);
        if !bad {
            return Some(s);
        }
    }
    None
}

fn find_charset(bytes: &[u8]) -> Option<&'static Encoding> {
    let head = String::from_utf8_lossy(&bytes[..bytes.len().min(8192)]).to_ascii_lowercase();
    let value = head
        .split_once("charset")?
        .1
        .trim_start()
        .strip_prefix('=')?
        .trim_start_matches([' ', '\t', '\'', '"']);
    let label = value
        .split(|c: char| !(c.is_ascii_alphanumeric() || matches!(c, '_' | '-' | '.')))
        .next()?;
    Encoding::for_label(label.as_bytes())
}

fn header_len(raw: &[u8]) -> usize {
    let mut n = 0;
    for line in raw.split_inclusive(|b| *b == b'\n') {
        n += line.len();
        if line == b"\n" || line == b"\r\n" {
            break;
        }
    }
    n
}

/// Only decode headers while synchronizing, even for a message with large attachments.
pub(super) fn headers(raw: &[u8]) -> Result<Message<'_>, AiMailError> {
    parse_parts(&raw[..header_len(raw)], true)
}

pub(super) fn parse(raw: &[u8]) -> Result<Message<'_>, AiMailError> {
    parse_parts(raw, false)
}

/// Keep original bytes intact for caching, including all binary attachments.
/// The parser handles RFC 2047 encoded words using its full_encoding feature.
fn parse_parts(raw: &[u8], headers_only: bool) -> Result<Message<'_>, AiMailError> {
    fn read(bytes: &[u8], headers_only: bool) -> Option<Message<'_>> {
        let parser = MessageParser::default();
        if headers_only {
            parser.parse_headers(bytes)
        } else {
            parser.parse(bytes)
        }
    }
    let error = || AiMailError::Mime("invalid RFC 5322 email".into());
    let end = if headers_only {
        raw.len()
    } else {
        header_len(raw)
    };
    let headers = &raw[..end];
    if std::str::from_utf8(headers).is_err() {
        let mut buffer = Vec::with_capacity(raw.len());
        let hint = find_charset(headers);
        for line in headers.split_inclusive(|b| *b == b'\n') {
            if let Some(decoded) = best_effort(line, hint) {
                buffer.extend_from_slice(decoded.as_bytes());
            } else {
                buffer.extend_from_slice(line);
            }
        }
        buffer.extend_from_slice(&raw[end..]);
        return read(&buffer, headers_only)
            .map(Message::into_owned)
            .ok_or_else(error);
    }
    read(raw, headers_only).ok_or_else(error)
}

/// Retry a broken text part from its original transfer-encoded bytes. Perform
/// this before HTML-to-text conversions so the two body views agree.
pub(super) fn repair_bodies(msg: &mut Message<'_>) {
    for part in &mut msg.parts {
        let Some(text) = part.text_contents() else {
            continue;
        };
        let declared = part
            .content_type()
            .and_then(|c| c.attribute("charset"))
            .and_then(|label| Encoding::for_label(label.as_bytes()));
        let broken = text.contains('\u{fffd}');
        if !broken && (declared != Some(WINDOWS_1252) || text.is_ascii()) {
            continue;
        }
        let Some(raw) = msg
            .raw_message
            .get(part.offset_body as usize..part.offset_end as usize)
        else {
            continue;
        };
        let data = match part.encoding {
            mail_parser::Encoding::Base64 => {
                mail_parser::decoders::base64::base64_decode(raw).map(Cow::Owned)
            }
            mail_parser::Encoding::QuotedPrintable => {
                mail_parser::decoders::quoted_printable::quoted_printable_decode(raw)
                    .map(Cow::Owned)
            }
            mail_parser::Encoding::None => Some(Cow::Borrowed(raw)),
        };
        let Some(data) = data else {
            continue;
        };
        if !broken && std::str::from_utf8(&data).is_err() {
            continue;
        }
        if let Some(value) = best_effort(&data, find_charset(&data)) {
            match &mut part.body {
                PartType::Text(s) | PartType::Html(s) => *s = Cow::Owned(value.into_owned()),
                _ => {}
            }
        }
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use base64::{engine::general_purpose::STANDARD, Engine};

    #[test]
    fn declared_chinese_headers_and_body() {
        for (label, enc, subject) in [
            ("gb2312", GB18030, "考试通知"),
            ("GB18030", GB18030, "考试通知"),
            ("Big5", BIG5, "考試通知"),
        ] {
            let b64 = STANDARD.encode(enc.encode(subject).0);
            let email=format!("From: =?{label}?B?{b64}?= <test@example.org>\r\nSubject: =?{label}?B?{b64}?=\r\nContent-Type: text/plain; charset={label}\r\nContent-Transfer-Encoding: base64\r\n\r\n{b64}");
            let preview = headers(email.as_bytes()).unwrap();
            assert_eq!(preview.subject(), Some(subject));
            assert_eq!(
                preview.from().unwrap().first().unwrap().name(),
                Some(subject)
            );
            let mut msg = parse(email.as_bytes()).unwrap();
            repair_bodies(&mut msg);
            assert_eq!(msg.subject(), Some(subject));
            assert_eq!(msg.from().unwrap().first().unwrap().name(), Some(subject));
            assert_eq!(msg.body_text(0).unwrap(), subject);
        }
    }

    #[test]
    fn raw_headers_and_mislabeled_body() {
        let bytes = GB18030.encode("课程更新").0;
        let mut email = b"Subject: ".to_vec();
        email.extend_from_slice(&bytes);
        email.extend_from_slice(b"\r\nContent-Type: text/plain; charset=utf-8\r\nContent-Transfer-Encoding: base64\r\n\r\n");
        email.extend_from_slice(STANDARD.encode(&bytes).as_bytes());
        let mut msg = parse(&email).unwrap();
        repair_bodies(&mut msg);
        assert_eq!(msg.subject(), Some("课程更新"));
        assert_eq!(msg.body_text(0).unwrap(), "课程更新");
    }
}
