use chrono::{Datelike, NaiveDate, NaiveTime, Weekday};
use dom_query::{Document, Selection};
use regex::Regex;
use serde::{Deserialize, Serialize};
use std::collections::HashMap;
use std::sync::LazyLock;

use crate::models::{CoreError, CourseComponent, Semester, WeekParity};

#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "SCREAMING_SNAKE_CASE")]
pub enum SisDiagnosticKind {
    TbdRoom,
    TbdTime,
    InvalidDates,
    OutOfSemesterDateRange,
    TimeOverlapInPreview,
}

#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
pub struct SisParseDiagnostic {
    pub kind: SisDiagnosticKind,
    pub course_code: String,
    pub section: Option<String>,
    pub message: String,
}

#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
pub struct ParsedSlotDraft {
    pub class_nbr: Option<String>,
    pub section: Option<String>,
    pub component: CourseComponent,
    pub weekdays: Vec<Weekday>,
    pub start_time: Option<NaiveTime>,
    pub end_time: Option<NaiveTime>,
    /// Clearing this field during review enables dynamic semester inheritance.
    pub start_date: Option<NaiveDate>,
    /// Clearing this field during review enables dynamic semester inheritance.
    pub end_date: Option<NaiveDate>,
    #[serde(default)]
    pub week_range: Option<(u32, u32)>,
    #[serde(default)]
    pub explicit_weeks: Option<Vec<u32>>,
    #[serde(default)]
    pub week_parity: Option<WeekParity>,
    pub effective_start_date: NaiveDate,
    pub effective_end_date: NaiveDate,
    pub location: Option<String>,
    pub is_location_tbd: bool,
    pub is_time_tbd: bool,
    #[serde(default)]
    pub has_overlap: bool,
    pub instructor: Option<String>,
}

#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
pub struct ParsedCourseDraft {
    pub code: String,
    pub title: String,
    pub status: Option<String>,
    pub units: Option<String>,
    pub grading: Option<String>,
    pub grade: Option<String>,
    pub meeting_count: usize,
    pub slots: Vec<ParsedSlotDraft>,
}

#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
pub struct SisParsePreview {
    pub parser_id: String,
    pub semester_id: String,
    pub semester_bounds: (NaiveDate, NaiveDate),
    pub courses: Vec<ParsedCourseDraft>,
    pub diagnostics: Vec<SisParseDiagnostic>,
}

/// Only the HTML clipboard representation retains the PeopleSoft field IDs.
pub trait SisScheduleParser {
    fn provider_id(&self) -> &'static str;
    fn parse(&self, html: &str, semester: &Semester) -> Result<SisParsePreview, CoreError>;
}

#[derive(Debug, Default, Clone, Copy)]
pub struct HkustSisParser;

static COURSE: LazyLock<Regex> =
    LazyLock::new(|| Regex::new(r"^([A-Z]{2,10})\s*(\d{3,6}[A-Z0-9]*)\s*[-–—−]\s*(.+)$").unwrap());
static SCHEDULE: LazyLock<Regex> = LazyLock::new(|| {
    Regex::new(r"(?i)^((?:Mo|Tu|We|Th|Fr|Sa|Su)+)\s+(\d{1,2}:?\d{2}\s*(?:AM|PM)?)\s*[-–—−]\s*(\d{1,2}:?\d{2}\s*(?:AM|PM)?)$").unwrap()
});

fn clean(text: &str) -> String {
    text.split_whitespace().collect::<Vec<_>>().join(" ")
}

fn cell(row: &Selection<'_>, selector: &str) -> Option<String> {
    let text = clean(&row.select_single(selector).text());
    (!text.is_empty()).then_some(text)
}

fn teachers(row: &Selection<'_>) -> Option<String> {
    let text = row
        .select_single("span[id^='DERIVED_CLS_DTL_SSR_INSTR_LONG$']")
        .formatted_text();
    let names = text
        .lines()
        .map(|s| clean(s.trim_end_matches([',', ' ', '\u{a0}'])))
        .filter(|s| !s.is_empty())
        .collect::<Vec<_>>()
        .join("; ");
    (!names.is_empty()).then_some(names)
}

#[derive(Clone)]
struct ClassInfo {
    number: Option<String>,
    section: Option<String>,
    component: CourseComponent,
}

impl ClassInfo {
    fn read(row: &Selection<'_>, first: Option<&Self>) -> Self {
        Self {
            number: cell(row, "span[id^='DERIVED_CLS_DTL_CLASS_NBR$']")
                .or_else(|| first?.number.clone()),
            section: cell(row, "span[id^='MTG_SECTION$']").or_else(|| first?.section.clone()),
            component: cell(row, "span[id^='MTG_COMP$']")
                .map(|s| CourseComponent::from_sis_label(&s))
                .or_else(|| first.map(|f| f.component.clone()))
                .unwrap_or(CourseComponent::Lecture),
        }
    }
}

fn index_of(element: &Selection<'_>) -> Option<usize> {
    element.attr("id")?.rsplit_once('$')?.1.parse().ok()
}

impl SisScheduleParser for HkustSisParser {
    fn provider_id(&self) -> &'static str {
        "hkust-peoplesoft-html"
    }

    fn parse(&self, html: &str, semester: &Semester) -> Result<SisParsePreview, CoreError> {
        semester.validate()?;
        let invalid = || {
            CoreError::Validation(
                "Copy the original My Class Schedule table from SIS, including course headings."
                    .into(),
            )
        };
        if !html.contains("trCLASS_MTG_VW$") || !html.contains("PAGROUPDIVIDER") {
            return Err(invalid());
        }
        // Parse as inert data. No browser, script execution or resource loading.
        let doc = Document::from(html);
        doc.select("script, style, noscript, template").remove();
        let mut groups = Vec::new();
        for group in doc
            .select("div[id^='win0divDERIVED_REGFRM1_DESCR20$']")
            .iter()
        {
            if let Some(id) = index_of(&group) {
                groups.push((id, group));
            }
        }
        if groups.is_empty() {
            // A selection containing only one course omits its outer PeopleSoft div.
            for table in doc.select("table.PSGROUPBOXWBO").iter() {
                let inner = table.select_single("table[id^='ACE_DERIVED_REGFRM1_DESCR20$']");
                if let Some(id) = index_of(&inner) {
                    groups.push((id, table));
                    break;
                }
            }
        }

        // Rows are numbered per course. Field suffixes inside them need not match.
        let mut rows: HashMap<usize, Vec<(usize, Selection<'_>)>> = HashMap::new();
        for row in doc.select("tr[id^='trCLASS_MTG_VW$']").iter() {
            let Some(id) = row.attr("id") else { continue };
            let Some((course, number)) =
                id.trim_start_matches("trCLASS_MTG_VW$").split_once("_row")
            else {
                continue;
            };
            if let (Ok(course), Ok(number)) = (course.parse::<usize>(), number.parse::<usize>()) {
                if number > 0 {
                    rows.entry(course).or_default().push((number, row));
                }
            }
        }
        let mut courses = Vec::new();
        let mut diagnostics = Vec::new();
        for (index, group) in groups {
            let Some(name) = cell(&group, "td.PAGROUPDIVIDER") else {
                continue;
            };
            let Some(mut meetings) = rows.remove(&index) else {
                return Err(invalid());
            };
            let (code, title) = if let Some(parts) = COURSE.captures(&name) {
                (format!("{} {}", &parts[1], &parts[2]), parts[3].to_string())
            } else {
                let (code, title) = name.split_once(" - ").ok_or_else(invalid)?;
                (code.to_string(), title.to_string())
            };
            let field = |prefix: &str| cell(&group, &format!("[id='{}${}']", prefix, index));
            let mut course = ParsedCourseDraft {
                code,
                title,
                status: field("STATUS"),
                units: field("DERIVED_REGFRM1_UNT_TAKEN"),
                grading: field("GB_DESCR"),
                grade: field("DERIVED_REGFRM1_CRSE_GRADE_OFF"),
                meeting_count: meetings.len(),
                slots: Vec::new(),
            };
            meetings.sort_by_key(|(n, _)| *n);
            let mut first = None;
            for (i, (number, row)) in meetings.iter().enumerate() {
                if *number != i + 1 {
                    return Err(invalid());
                }
                let info = ClassInfo::read(row, first.as_ref());
                first.get_or_insert_with(|| info.clone());
                add_meeting(&mut course, &mut diagnostics, semester, row, info);
            }
            courses.push(course);
        }
        if courses.is_empty() || !rows.is_empty() {
            return Err(invalid());
        }
        // Unscheduled rows are reported, but do not prevent importing the other classes.
        courses.retain(|course| !course.slots.is_empty());
        detect_preview_overlaps(&mut courses, &mut diagnostics);
        Ok(SisParsePreview {
            parser_id: self.provider_id().to_string(),
            semester_id: semester.id.to_string(),
            semester_bounds: (semester.start_date, semester.end_date),
            courses,
            diagnostics,
        })
    }
}

fn clock(s: &str) -> Option<NaiveTime> {
    let value = s.replace(' ', "").to_ascii_uppercase();
    ["%I:%M%p", "%H:%M", "%H%M"]
        .iter()
        .find_map(|f| NaiveTime::parse_from_str(&value, f).ok())
}

fn schedule(s: &str) -> Option<(Vec<Weekday>, NaiveTime, NaiveTime)> {
    let parts = SCHEDULE.captures(s)?;
    let mut days = Vec::new();
    for pair in parts[1].to_ascii_lowercase().as_bytes().chunks_exact(2) {
        let day = match pair {
            b"mo" => Weekday::Mon,
            b"tu" => Weekday::Tue,
            b"we" => Weekday::Wed,
            b"th" => Weekday::Thu,
            b"fr" => Weekday::Fri,
            b"sa" => Weekday::Sat,
            b"su" => Weekday::Sun,
            _ => return None,
        };
        if !days.contains(&day) {
            days.push(day);
        }
    }
    let start = clock(&parts[2])?;
    let end = clock(&parts[3])?;
    (start < end).then_some((days, start, end))
}

fn dates(s: &str) -> Option<(NaiveDate, NaiveDate)> {
    let (start, end) = s.split_once(['-', '–', '—'])?;
    let parse = |date: &str| NaiveDate::parse_from_str(date.trim(), "%d/%m/%Y").ok();
    let (start, end) = (parse(start)?, parse(end)?);
    (start <= end).then_some((start, end))
}

fn add_meeting(
    course: &mut ParsedCourseDraft,
    diagnostics: &mut Vec<SisParseDiagnostic>,
    semester: &Semester,
    row: &Selection<'_>,
    info: ClassInfo,
) {
    let mut warn = |kind, message: &str| {
        diagnostics.push(SisParseDiagnostic {
            kind,
            course_code: course.code.clone(),
            section: info.section.clone(),
            message: message.into(),
        })
    };
    let Some((mut days, start_time, end_time)) = cell(row, "span[id^='MTG_SCHED$']")
        .as_deref()
        .and_then(schedule)
    else {
        warn(
            SisDiagnosticKind::TbdTime,
            "No usable meeting time. Skipped.",
        );
        return;
    };
    let Some((start, end)) = cell(row, "span[id^='MTG_DATES$']")
        .as_deref()
        .and_then(dates)
    else {
        warn(
            SisDiagnosticKind::InvalidDates,
            "Missing or invalid SIS dates. Skipped.",
        );
        return;
    };
    let Some(first) = start
        .iter_days()
        .take(7)
        .find(|d| days.contains(&d.weekday()) && *d <= end)
    else {
        warn(
            SisDiagnosticKind::InvalidDates,
            "No matching weekday in date range. Skipped.",
        );
        return;
    };
    if start < semester.start_date || end > semester.end_date {
        warn(
            SisDiagnosticKind::OutOfSemesterDateRange,
            "Dates extend beyond the selected term.",
        );
    }
    // HKUST-iCalendar only emits RRULE when ceil((end-start)/7) > 1.
    let (start, end) = if (end - start).num_days() <= 7 {
        days = vec![first.weekday()];
        (first, first)
    } else {
        (start, end)
    };
    let location = cell(row, "span[id^='MTG_LOC$']").map(|s| s.replacen(',', ".", 1));
    let is_location_tbd = location
        .as_deref()
        .is_none_or(|s| matches!(s.to_ascii_uppercase().as_str(), "TBD" | "TBA"));
    if is_location_tbd {
        warn(SisDiagnosticKind::TbdRoom, "Room is TBD/TBA.");
    }
    let instructor = teachers(row);
    course.slots.push(ParsedSlotDraft {
        class_nbr: info.number,
        section: info.section,
        component: info.component,
        weekdays: days,
        start_time: Some(start_time),
        end_time: Some(end_time),
        start_date: Some(start),
        end_date: Some(end),
        effective_start_date: start,
        effective_end_date: end,
        week_range: None,
        explicit_weeks: None,
        week_parity: None,
        location,
        is_location_tbd,
        is_time_tbd: false,
        has_overlap: false,
        instructor,
    });
}

fn detect_preview_overlaps(
    courses: &mut [ParsedCourseDraft],
    diagnostics: &mut Vec<SisParseDiagnostic>,
) {
    let mut slots = Vec::new();
    for course in courses {
        for slot in &mut course.slots {
            slots.push((course.code.as_str(), slot));
        }
    }
    for i in 0..slots.len() {
        let (prior, tail) = slots.split_at_mut(i);
        let (code, a) = &mut tail[0];
        for (other, b) in prior {
            if a.start_time >= b.end_time || b.start_time >= a.end_time {
                continue;
            }
            let from = a.effective_start_date.max(b.effective_start_date);
            let until = a.effective_end_date.min(b.effective_end_date);
            let overlapping_day = a.weekdays.iter().copied().find(|day| {
                b.weekdays.contains(day)
                    && from
                        .iter_days()
                        .take(7)
                        .any(|d| d <= until && d.weekday() == *day)
            });
            let Some(day) = overlapping_day else {
                continue;
            };
            a.has_overlap = true;
            b.has_overlap = true;
            diagnostics.push(SisParseDiagnostic {
                kind: SisDiagnosticKind::TimeOverlapInPreview,
                course_code: format!(
                    "{other} {} / {code} {}",
                    b.section.as_deref().unwrap_or(""),
                    a.section.as_deref().unwrap_or("")
                ),
                section: None,
                message: format!("Overlapping meetings on {day:?}."),
            });
        }
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    const FULL: &str = include_str!("../../../fixtures/sis/hkust_schedule.html");
    const SINGLE: &str = include_str!("../../../fixtures/sis/hkust_single.html");
    const PARTS: &str = include_str!("../../../fixtures/sis/hkust_segments.html");

    fn parse(html: &str) -> Result<SisParsePreview, CoreError> {
        let (start, end) = dates("01/09/2026 - 05/12/2026").unwrap();
        HkustSisParser.parse(html, &Semester::new("Fall 2026", start, end).unwrap())
    }

    #[test]
    fn whole_page_non_contiguous_indices_and_nested_instructors() {
        let p = parse(FULL).unwrap();
        assert_eq!(p.courses.len(), 2);
        let c = &p.courses[0];
        assert_eq!(c.code, "COMP 2011");
        assert_eq!(c.title, "Programming & Data Structures");
        assert_eq!(c.status.as_deref(), Some("Enrolled"));
        assert_eq!(c.units.as_deref(), Some("3.00"));
        assert_eq!(c.meeting_count, 2);
        assert_eq!(c.slots.len(), 2);
        let s = &c.slots[0];
        assert_eq!(s.weekdays, vec![Weekday::Mon, Weekday::Wed]);
        assert_eq!(s.instructor.as_deref(), Some("Prof. Chan; Dr. Lee"));
        assert_eq!(s.location.as_deref(), Some("Rm 2464. Lift 25-26"));
        assert_eq!(s.start_time, NaiveTime::from_hms_opt(10, 30, 0));
        assert_eq!(c.slots[1].component, CourseComponent::Lab);
        assert_eq!(c.slots[1].instructor.as_deref(), Some("TA Staff"));
        assert_eq!(
            p.courses[1].slots[1].start_time,
            NaiveTime::from_hms_opt(12, 0, 0)
        );
        assert_eq!(p.courses[1].slots[1].component, CourseComponent::Tutorial);
        assert!(p.diagnostics.is_empty());
    }

    #[test]
    fn single_course_without_outer_div_and_one_off() {
        let p = parse(SINGLE).unwrap();
        assert_eq!(
            p.courses[0].slots[0].start_time,
            NaiveTime::from_hms_opt(13, 30, 0)
        );
        assert!(p.courses[0].slots[0].is_location_tbd);
        let html = SINGLE
            .replace("Tu 01:30PM", "MoWe 01:30PM")
            .replace("05/12/2026", "08/09/2026");
        let short = parse(&html).unwrap();
        assert_eq!(short.courses[0].slots.len(), 1);
        let slot = &short.courses[0].slots[0];
        assert_eq!(slot.weekdays, vec![Weekday::Wed]);
        assert_eq!(slot.start_date, NaiveDate::from_ymd_opt(2026, 9, 2));
        assert_eq!(slot.end_date, slot.start_date);
        assert_eq!(clock("12:00AM"), NaiveTime::from_hms_opt(0, 0, 0));
        assert_eq!(clock("4:30PM"), NaiveTime::from_hms_opt(16, 30, 0));
    }

    #[test]
    fn blank_class_fields_inherit_first_meeting_not_last_lab_or_tutorial() {
        let p = parse(PARTS).unwrap();
        let s = &p.courses[0].slots;
        assert_eq!(s.len(), 3);
        assert_eq!(s[1].component, CourseComponent::Tutorial);
        assert_eq!(s[1].start_time, NaiveTime::from_hms_opt(8, 30, 0));
        assert_eq!(s[2].class_nbr.as_deref(), Some("3104"));
        assert_eq!(s[2].section.as_deref(), Some("LA2"));
        assert_eq!(s[2].component, CourseComponent::Lab);
        // Both Monday segments overlap HUMA L1. Friday overlaps HUMA T1A by 20 minutes.
        assert!(s[0].has_overlap && s[2].has_overlap && s[1].has_overlap);
        assert!(p.courses[2].slots[1].has_overlap);
        assert!(p.courses[1].slots.iter().all(|slot| !slot.has_overlap));
        let adjacent = parse(&PARTS.replace("Fr 09:30", "Fr 09:50")).unwrap();
        assert!(!adjacent.courses[0].slots[1].has_overlap);
        assert!(!adjacent.courses[2].slots[1].has_overlap);
        assert!(p.courses[2].slots[0].has_overlap);
        assert_eq!(s[2].location.as_deref(), Some("Rm 2132B"));
        assert_eq!(s[2].start_date, NaiveDate::from_ymd_opt(2026, 10, 19));
        assert_eq!(
            p.courses[1].slots[0].start_date,
            NaiveDate::from_ymd_opt(2026, 9, 1)
        );
        for kind in [
            SisDiagnosticKind::TbdRoom,
            SisDiagnosticKind::OutOfSemesterDateRange,
            SisDiagnosticKind::TimeOverlapInPreview,
        ] {
            assert!(p.diagnostics.iter().any(|d| d.kind == kind));
        }
    }

    #[test]
    fn rejects_text_incomplete_html_and_unusable_times() {
        assert!(parse("COMP 2011 - Example\n1234 L1 Lecture MoWe 10:30 - 11:50").is_err());
        assert!(parse("<table><tr><td>MoWe 10:30 - 11:50</td></tr></table>").is_err());
        assert!(parse(&SINGLE.replace("_row1", "_row2")).is_err());
        let partial = parse(
            &FULL
                .replace("MoWe 10:30AM - 11:50AM", "TBA")
                .replace("Th 15:00 - 16:50", "TBA"),
        )
        .unwrap();
        assert_eq!(partial.courses.len(), 1);
        assert_eq!(partial.courses[0].code, "MATH 1013");
        assert_eq!(partial.diagnostics.len(), 2);
        for html in [
            SINGLE.replace("Tu 01:30PM - 02:50PM", "TBA"),
            SINGLE.replace("01/09/2026", "31/02/2026"),
            SINGLE.replace("01/09/2026 - 05/12/2026", ""),
        ] {
            let p = parse(&html).unwrap();
            assert!(p.courses.is_empty());
            assert!(!p.diagnostics.is_empty());
        }
    }
}
