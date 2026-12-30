pub mod audit_log;
mod email_pdf;
mod mail_text;
pub mod credential_store;
pub mod imap_client;
pub mod llm_client;
pub mod llm_presets;
pub mod mail_filter;
pub mod mime_pipeline;
pub mod oauth_m365;
pub mod pdf_pipeline;
pub mod proposals;
pub mod self_test;
pub mod service;

pub use audit_log::{
    get_ai_invocation_detail, get_ai_logged_file, init_ai_mail_schema, list_ai_invocations,
    query_system_logs, record_ai_invocation, record_system_log, redact_secrets,
    run_retention_cleanup, AiFileRole, AiInvocationRecord, AiInvocationSummary, AiLoggedFile,
    AiMailError, AiSourceKind, CleanupReport, LogLevel, SystemLogEntry,
};
pub use credential_store::{InMemorySecretStore, SecretStore, WindowsCredentialStore};
pub use imap_client::{
    encode_xoauth2_sasl, quote_imap_string, ImapClient, ImapConfig, ImapError, ImapMessageHeader,
    ImapRawMessage, ImapTlsMode, MailboxSummary,
};
pub use llm_client::{
    build_openai_chat_payload, invoke_audited_json, AuditedLlmResult, LlmStructuredRequest,
    MultimodalAttachment,
};
pub use llm_presets::{
    EmailMultimodalPolicy, LlmCapabilityError, LlmPresetKind, LlmProtocol, LlmProviderConfig,
    PdfRouteStrategy, RegionEndpoint, StructuredOutputMode,
};
pub use mail_filter::{FilterDecision, MailPreFilterConfig};
pub use mime_pipeline::{prepare_multimodal_email, PreparedMultimodalEmail};
pub use oauth_m365::{
    build_authorization_url, compute_pkce_s256_challenge, exchange_authorization_code,
    generate_pkce_verifier, parse_callback_query, refresh_access_token, M365OAuthConfig,
    OAuthError, OAuthTokenResponse, THUNDERBIRD_CLIENT_ID,
};
pub use pdf_pipeline::{
    extract_pdf_page_texts, prepare_calendar_pdf, PdfRasterizer, PreparedCalendarPdf,
    WinRtPdfRasterizer,
};
pub use proposals::{
    calendar_pdf_extraction_json_schema, commit_proposal_to_authority, compute_proposal_conflicts,
    convert_calendar_rule_to_actions, convert_email_item_to_action, email_extraction_json_schema,
    get_proposal, insert_proposal, list_proposals, reject_proposal, AiProposal,
    LlmCalendarPdfExtractionResponse, LlmCalendarRuleItem, LlmEmailExtractionResponse,
    LlmEmailProposalItem, ProposalActionPayload, ProposalConflictWarning, ProposalStatus,
};
pub use service::{
    AiMailService, CreateMailAccountRequest, InboxMessageAttachment, InboxMessageContent,
    IngestEmailOutcome, M365InteractiveOAuthRequest, MailAccountInfo, MailProviderKind,
    SyncMailOutcome,
};
