use serde::{Deserialize, Serialize};
use thiserror::Error;

/// Built-in LLM provider presets aligned strictly with `docs/LLM_PROVIDERS.md` (verified 2026-12-22).
/// This application exclusively targets multimodal vision-capable models.
#[derive(Debug, Clone, Copy, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "SCREAMING_SNAKE_CASE")]
pub enum LlmPresetKind {
    Gemini,
    MiniMax,
    Kimi,
    DeepSeek,
    Custom,
}

#[derive(Debug, Clone, Copy, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "SCREAMING_SNAKE_CASE")]
pub enum LlmProtocol {
    GeminiNativeRest,
    OpenAiCompatible,
}

#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "SCREAMING_SNAKE_CASE")]
pub enum RegionEndpoint {
    International,
    ChinaMainland,
    UsHosting,
    CustomUrl(String),
}

#[derive(Debug, Clone, Copy, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "SCREAMING_SNAKE_CASE")]
pub enum StructuredOutputMode {
    JsonSchema,
    JsonObject,
    PromptOnly,
}

#[derive(Debug, Clone, Copy, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "SCREAMING_SNAKE_CASE")]
pub enum PdfRouteStrategy {
    NativePdf,
    RasterizePagesWithTextLayer,
}

#[derive(Debug, Error, PartialEq, Eq)]
pub enum LlmCapabilityError {
    #[error("only multimodal vision models are supported; model '{model_id}' must have supports_vision = true")]
    MultimodalVisionRequired { model_id: String },
}

/// Unified email multimodal payload policy:
/// Controls image selection for composing a single PDF after an explicit send.
#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
pub struct EmailMultimodalPolicy {
    pub include_mime_text: bool,
    pub extract_cid_inline_images: bool,
    pub download_external_inline_images: bool,
    pub max_inline_images: usize,
    pub max_single_image_bytes: usize,
    pub min_tracking_pixel_bytes: usize,
}

impl Default for EmailMultimodalPolicy {
    fn default() -> Self {
        Self {
            include_mime_text: true,
            extract_cid_inline_images: true,
            download_external_inline_images: true,
            max_inline_images: 12,
            max_single_image_bytes: 10 * 1024 * 1024,
            min_tracking_pixel_bytes: 2048,
        }
    }
}

#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
pub struct LlmProviderConfig {
    pub preset: LlmPresetKind,
    pub protocol: LlmProtocol,
    pub region: RegionEndpoint,
    pub base_url: String,
    pub model_id: String,
    pub supports_native_pdf: bool,
    pub supports_vision: bool,
    pub structured_output_mode: StructuredOutputMode,
    pub max_payload_bytes: usize,
    /// When `true`, external https:// image URLs are forbidden (must use base64 data URI or uploaded file ref).
    pub forbid_external_image_urls: bool,
    #[serde(default)]
    pub has_api_key: bool,
}

impl LlmProviderConfig {
    pub fn from_preset(preset: LlmPresetKind, region: RegionEndpoint) -> Self {
        match preset {
            LlmPresetKind::Gemini => Self {
                preset,
                protocol: LlmProtocol::GeminiNativeRest,
                base_url: match &region {
                    RegionEndpoint::CustomUrl(u) => u.clone(),
                    _ => "https://generativelanguage.googleapis.com/v1beta".to_string(),
                },
                region,
                model_id: "gemini-helium".to_string(),
                supports_native_pdf: true,
                supports_vision: true,
                structured_output_mode: StructuredOutputMode::JsonSchema,
                max_payload_bytes: 20 * 1024 * 1024,
                forbid_external_image_urls: false,
                has_api_key: false,
            },
            LlmPresetKind::MiniMax => Self {
                preset,
                protocol: LlmProtocol::OpenAiCompatible,
                base_url: match &region {
                    RegionEndpoint::ChinaMainland => "https://api.minimaxi.com/v1".to_string(),
                    RegionEndpoint::UsHosting => "https://api-us.minimax.io/v1".to_string(),
                    RegionEndpoint::CustomUrl(u) => u.clone(),
                    RegionEndpoint::International => "https://api.minimax.io/v1".to_string(),
                },
                region,
                model_id: "MiniMax-M4".to_string(),
                supports_native_pdf: false,
                supports_vision: true,
                structured_output_mode: StructuredOutputMode::JsonSchema,
                max_payload_bytes: 20 * 1024 * 1024,
                forbid_external_image_urls: false,
                has_api_key: false,
            },
            LlmPresetKind::Kimi => Self {
                preset,
                protocol: LlmProtocol::OpenAiCompatible,
                base_url: match &region {
                    RegionEndpoint::International => "https://api.moonshot.ai/v1".to_string(),
                    RegionEndpoint::CustomUrl(u) => u.clone(),
                    _ => "https://api.moonshot.cn/v1".to_string(),
                },
                region,
                model_id: "kimi-k3".to_string(),
                supports_native_pdf: false,
                supports_vision: true,
                structured_output_mode: StructuredOutputMode::JsonSchema,
                max_payload_bytes: 100 * 1024 * 1024,
                // Verified constraint: Moonshot API does not fetch external https:// image URLs directly.
                forbid_external_image_urls: true,
                has_api_key: false,
            },
            LlmPresetKind::DeepSeek => Self {
                preset,
                protocol: LlmProtocol::OpenAiCompatible,
                base_url: match &region {
                    RegionEndpoint::CustomUrl(u) => u.clone(),
                    _ => "https://api.deepseek.com".to_string(),
                },
                region,
                // Multimodal-only architecture: exclusively use deepseek-flash.
                model_id: "deepseek-flash".to_string(),
                supports_native_pdf: true,
                supports_vision: true,
                structured_output_mode: StructuredOutputMode::JsonObject,
                max_payload_bytes: 20 * 1024 * 1024,
                forbid_external_image_urls: false,
                has_api_key: false,
            },
            LlmPresetKind::Custom => Self {
                preset,
                protocol: LlmProtocol::OpenAiCompatible,
                base_url: match &region {
                    RegionEndpoint::CustomUrl(u) => u.clone(),
                    _ => "http://127.0.0.1:11434/v1".to_string(),
                },
                region,
                model_id: String::new(),
                supports_native_pdf: false,
                supports_vision: true,
                structured_output_mode: StructuredOutputMode::JsonObject,
                max_payload_bytes: 20 * 1024 * 1024,
                forbid_external_image_urls: false,
                has_api_key: false,
            },
        }
    }

    pub fn with_model_override(mut self, model_id: impl Into<String>) -> Self {
        self.model_id = model_id.into();
        self
    }

    /// Ensures the configured provider satisfies the multimodal-only requirement.
    pub fn validate(&self) -> Result<(), LlmCapabilityError> {
        if !self.supports_vision {
            return Err(LlmCapabilityError::MultimodalVisionRequired {
                model_id: self.model_id.clone(),
            });
        }
        Ok(())
    }

    /// Determines how an academic calendar PDF should be routed.
    pub fn route_pdf(&self) -> Result<PdfRouteStrategy, LlmCapabilityError> {
        self.validate()?;
        if self.supports_native_pdf {
            Ok(PdfRouteStrategy::NativePdf)
        } else {
            Ok(PdfRouteStrategy::RasterizePagesWithTextLayer)
        }
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn presets_match_verified_multimodal_only_llm_provider_specs() {
        let gemini = LlmProviderConfig::from_preset(LlmPresetKind::Gemini, RegionEndpoint::International);
        assert_eq!(gemini.protocol, LlmProtocol::GeminiNativeRest);
        assert!(gemini.supports_native_pdf);
        assert!(gemini.supports_vision);
        assert_eq!(gemini.route_pdf().unwrap(), PdfRouteStrategy::NativePdf);

        let minimax_cn = LlmProviderConfig::from_preset(LlmPresetKind::MiniMax, RegionEndpoint::ChinaMainland);
        assert_eq!(minimax_cn.base_url, "https://api.minimaxi.com/v1");
        assert!(minimax_cn.supports_vision);
        assert_eq!(minimax_cn.route_pdf().unwrap(), PdfRouteStrategy::RasterizePagesWithTextLayer);

        let kimi = LlmProviderConfig::from_preset(LlmPresetKind::Kimi, RegionEndpoint::ChinaMainland);
        assert_eq!(kimi.base_url, "https://api.moonshot.cn/v1");
        assert!(kimi.supports_vision);
        assert!(kimi.forbid_external_image_urls);
        assert_eq!(kimi.max_payload_bytes, 100 * 1024 * 1024);

        let ds_flash = LlmProviderConfig::from_preset(LlmPresetKind::DeepSeek, RegionEndpoint::International);
        assert_eq!(ds_flash.model_id, "deepseek-flash");
        assert!(ds_flash.supports_vision);
        assert_eq!(ds_flash.structured_output_mode, StructuredOutputMode::JsonObject);
        assert_eq!(ds_flash.route_pdf().unwrap(), PdfRouteStrategy::NativePdf);

        let mut custom = LlmProviderConfig::from_preset(LlmPresetKind::Custom, RegionEndpoint::International);
        assert!(custom.supports_vision);
        assert!(custom.validate().is_ok());
        custom.supports_vision = false;
        assert!(matches!(
            custom.route_pdf(),
            Err(LlmCapabilityError::MultimodalVisionRequired { .. })
        ));
    }

    #[test]
    fn default_email_policy_downloads_inline_images_and_sends_mime_text() {
        let policy = EmailMultimodalPolicy::default();
        assert!(policy.include_mime_text);
        assert!(policy.extract_cid_inline_images);
        assert!(policy.download_external_inline_images);
        assert!(policy.max_inline_images > 0);
        assert!(policy.max_single_image_bytes > policy.min_tracking_pixel_bytes);
    }
}
