use win_ai_mail::self_test::{run_generic_imap_self_test, run_m365_oauth_xoauth2_self_test};

#[tokio::test]
async fn poc1_m365_oauth_pkce_and_xoauth2_imap_succeed() {
    let report = run_m365_oauth_xoauth2_self_test()
        .await
        .expect("M365 OAuth2 + XOAUTH2 self-test should pass");
    assert!(!report.details.is_empty());
}

#[tokio::test]
async fn poc2_generic_imap_implicit_tls_and_starttls_succeed() {
    let report = run_generic_imap_self_test()
        .await
        .expect("Generic IMAP TLS/STARTTLS self-test should pass");
    assert!(!report.details.is_empty());
}
