use serde::{Deserialize, Serialize};

#[derive(Debug, Clone, Default, PartialEq, Eq, Serialize, Deserialize)]
#[serde(default)]
pub struct MailPreFilterConfig {
    pub sender_whitelist: Vec<String>,
    pub sender_blacklist: Vec<String>,
    // Existing saved subject keywords are positive matches.
    #[serde(alias = "subject_keywords")]
    pub subject_whitelist: Vec<String>,
    pub subject_blacklist: Vec<String>,
}

#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
#[serde(tag = "decision", rename_all = "SCREAMING_SNAKE_CASE")]
pub enum FilterDecision {
    Pass { reason: String },
    SkipBlacklisted { field: String, matched_rule: String },
}

impl FilterDecision {
    pub fn should_process(&self) -> bool {
        matches!(self, Self::Pass { .. })
    }
}

impl MailPreFilterConfig {
    // Use the same starter lists for installations without a saved configuration.
    // An explicitly emptied list remains empty.
    pub fn starter_rules() -> Self {
        let strings = |items: &[&str]| items.iter().map(|s| s.to_string()).collect();
        Self {
            sender_whitelist: strings(&["@ust.hk", "@connect.ust.hk", "canvas"]),
            sender_blacklist: strings(&["promo@", "newsletter@", "marketing@", "unsubscribe"]),
            subject_whitelist: strings(&[
                "exam", "midterm", "final", "quiz", "reschedul", "cancel", "make-up", "makeup",
                "venue", "lecture", "deadline", "calendar", "holiday", "考试", "期中", "期末",
                "停课", "调课", "补课", "放假", "调休", "校历", "截止", "教室",
            ]),
            subject_blacklist: vec![],
        }
    }

    pub fn evaluate(&self, sender: &str, subject: &str) -> FilterDecision {
        let sender = sender.to_lowercase();
        let subject = subject.to_lowercase();
        // A match on either allow list wins over both block lists.
        for (allow, field, value, rules) in [
            (true, "sender", &sender, &self.sender_whitelist),
            (true, "subject", &subject, &self.subject_whitelist),
            (false, "sender", &sender, &self.sender_blacklist),
            (false, "subject", &subject, &self.subject_blacklist),
        ] {
            for rule in rules {
                let rule = rule.trim();
                if rule.is_empty() || !value.contains(&rule.to_lowercase()) {
                    continue;
                }
                return if allow {
                    FilterDecision::Pass { reason: format!("{field}_whitelist:{rule}") }
                } else {
                    FilterDecision::SkipBlacklisted {
                        field: field.into(),
                        matched_rule: rule.into(),
                    }
                };
            }
        }
        FilterDecision::Pass { reason: "no_blacklist_match".into() }
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn allow_lists_win_and_fields_do_not_cross_match() {
        let cfg = MailPreFilterConfig {
            sender_whitelist: vec![" teacher@ ".into()],
            sender_blacklist: vec!["news@".into(), "   ".into()],
            subject_whitelist: vec!["考试".into()],
            subject_blacklist: vec!["Sale".into()],
        };
        assert!(cfg.evaluate("Teacher@test.hk", "SALE").should_process());
        assert!(cfg.evaluate("news@test.hk", "Sale 考试").should_process());
        assert!(cfg.evaluate("sale@test.hk", "news@").should_process());
        assert!(cfg.evaluate("test@test.hk", "normal").should_process());
        assert!(matches!(cfg.evaluate("news@test.hk", "other"), FilterDecision::SkipBlacklisted { field, .. } if field == "sender"));
        assert!(matches!(cfg.evaluate("other@test.hk", "SALE"), FilterDecision::SkipBlacklisted { field, matched_rule } if field == "subject" && matched_rule == "Sale"));
    }

    #[test]
    fn upgrade_keeps_positive_keywords_and_passes_unmatched() {
        let cfg: MailPreFilterConfig = serde_json::from_str(
            r#"{"subject_keywords":["exam"],"sender_blacklist":["news"],"allow_unmatched":false}"#,
        ).unwrap();
        assert!(cfg.evaluate("news", "EXAM").should_process());
        assert!(cfg.evaluate("other", "hello").should_process());
        assert!(!cfg.evaluate("news", "other").should_process());
    }
}
