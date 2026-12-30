//! Windows-only module admission. The desktop owns the atomic registry; neither a plugin
//! nor the phone gets an API for changing it. No network or scheduled work is started here.
use axum::{extract::State, http::StatusCode, middleware::Next, response::Response};
use serde::Deserialize;
use std::{collections::HashMap, fs::File, io::Read, path::PathBuf, sync::Arc};

pub(crate) const DISPLAY: &str = "scheduler.tablink";
pub(crate) const MAIL: &str = "scheduler.mail";
pub(crate) const CANVAS: &str = "scheduler.canvas";
pub(crate) const HKUST: &str = "scheduler.hkust";

#[derive(Clone, Default)]
pub struct ModulePolicy {
    // None is the standalone/lab mode. A managed installation must have a readable catalog.
    root: Option<Arc<PathBuf>>,
}

#[derive(Deserialize)]
#[serde(deny_unknown_fields)]
struct Registry {
    schema: u32,
    revision: uuid::Uuid,
    #[serde(deserialize_with = "read_entries")]
    installed: HashMap<String, Registration>,
}

#[derive(Deserialize)]
#[serde(deny_unknown_fields)]
struct Registration {
    enabled: bool,
    digest: String,
    importer: bool,
}

fn read_entries<'de, D>(input: D) -> Result<HashMap<String, Registration>, D::Error>
where
    D: serde::Deserializer<'de>,
{
    use serde::de::{Error, MapAccess, Visitor};
    struct Entries;
    impl<'de> Visitor<'de> for Entries {
        type Value = HashMap<String, Registration>;

        fn expecting(&self, f: &mut std::fmt::Formatter<'_>) -> std::fmt::Result {
            f.write_str("unique module registrations")
        }

        fn visit_map<M: MapAccess<'de>>(self, mut map: M) -> Result<Self::Value, M::Error> {
            let mut result = HashMap::new();
            while let Some((id, registration)) = map.next_entry::<String, Registration>()? {
                if result.len() >= 48
                    || !valid_id(&id)
                    || registration.digest.len() != 64
                    || !registration
                        .digest
                        .bytes()
                        .all(|c| c.is_ascii_digit() || (b'a'..=b'f').contains(&c))
                    || result.insert(id, registration).is_some()
                {
                    return Err(Error::custom("invalid module registration"));
                }
            }
            Ok(result)
        }
    }
    input.deserialize_map(Entries)
}

fn valid_id(id: &str) -> bool {
    id.len() <= 80
        && (2..=6).contains(&id.split('.').count())
        && id.split('.').all(|part| {
            part.len() <= 31
                && part.as_bytes().first().is_some_and(u8::is_ascii_lowercase)
                && part
                    .bytes()
                    .all(|c| c.is_ascii_lowercase() || c.is_ascii_digit() || c == b'-')
        })
}

fn bounded(path: PathBuf, limit: u64) -> Option<Vec<u8>> {
    let mut file = File::open(path).ok()?.take(limit + 1);
    let mut bytes = Vec::new();
    let count = file.read_to_end(&mut bytes).ok()?;
    (count != 0 && count as u64 <= limit).then_some(bytes)
}

impl ModulePolicy {
    pub fn managed(root: PathBuf) -> Self {
        Self {
            root: Some(Arc::new(root)),
        }
    }

    async fn allows(&self, id: &str, importing: bool, expected_digest: Option<&str>) -> bool {
        let Some(root) = self.root.clone() else {
            return true;
        };
        let id = id.to_owned();
        let expected = expected_digest.map(str::to_owned);
        tokio::task::spawn_blocking(move || {
            // Bound both reads, including malformed files. Never cache an earlier enable decision.
            let catalog = bounded(root.join("catalog.json"), 32 * 1024)?;
            let registry: Registry = serde_json::from_slice(&catalog).ok()?;
            let item = registry.installed.get(&id)?;
            if registry.schema != 1
                || registry.revision.is_nil()
                || !item.enabled
                || expected.is_some_and(|digest| digest != item.digest)
                || (importing && !item.importer)
            {
                return None;
            }
            let path = root
                .join("packages")
                .join(format!("{}.schedplugin", item.digest));
            let bytes = bounded(path, 1024 * 1024)?;
            if sync_engine::sha256_hex(&bytes) != item.digest {
                return None;
            }
            // Bundled services use plain declarative manifests. Swapping two valid
            // blobs must not activate a different service, especially a LAN display.
            if id.starts_with("scheduler.") {
                let manifest: serde_json::Value = serde_json::from_slice(&bytes).ok()?;
                if manifest.get("id")?.as_str()? != id
                    || manifest.get("apiVersion")?.as_u64()? != 1
                    || item.importer != manifest.get("importer").is_some()
                {
                    return None;
                }
            }
            Some(())
        })
        .await
        .ok()
        .flatten()
        .is_some()
    }

    pub(crate) async fn enabled(&self, id: &str) -> bool {
        self.allows(id, false, None).await
    }

    pub(crate) async fn require_importer(
        &self,
        parser: &str,
        digest: Option<&str>,
    ) -> Result<(), (StatusCode, String)> {
        let id = match parser {
            "hkust-peoplesoft-html" => HKUST,
            other => other,
        };
        if !self.allows(id, true, digest).await {
            return Err(disabled());
        }
        Ok(())
    }
}

pub(crate) fn disabled() -> (StatusCode, String) {
    (StatusCode::SERVICE_UNAVAILABLE, "module disabled".into())
}

// Keep the existing display handler, role checks, paging, serialization and byte budget intact.
pub(crate) async fn tablink(
    State(policy): State<ModulePolicy>,
    request: axum::extract::Request,
    next: Next,
) -> Result<Response, StatusCode> {
    if !policy.enabled(DISPLAY).await {
        return Err(StatusCode::SERVICE_UNAVAILABLE);
    }
    Ok(next.run(request).await)
}
