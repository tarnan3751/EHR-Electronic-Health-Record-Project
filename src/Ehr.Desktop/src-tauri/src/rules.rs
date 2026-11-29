//! The rules for a phrase, checked here for an immediate answer. The server checks the same ones and has the last
//! word (QuickTextInput in src/Ehr.Domain/QuickTexts): change both together.

use std::collections::BTreeMap;

/// Problems with a phrase, by field ("shortcut" or "body"). Empty when it's fine.
pub type Problems = BTreeMap<&'static str, &'static str>;

/// Lengths count UTF-16 units, as .NET does, so the two sides agree.
pub fn check(shortcut: &str, body: &str) -> Problems {
    let mut problems = Problems::new();

    let rest = shortcut.strip_prefix('.').unwrap_or_default();
    if shortcut.trim().is_empty() {
        problems.insert("shortcut", "Shortcut is required.");
    } else if shortcut.encode_utf16().count() > 32 {
        problems.insert("shortcut", "Shortcut must be 32 characters or fewer.");
    } else if rest.is_empty()
        || !rest
            .chars()
            .all(|c| c.is_ascii_alphanumeric() || c == '_' || c == '-')
    {
        problems.insert(
            "shortcut",
            "Shortcut must start with a period, then letters, numbers, - or _.",
        );
    }

    if body.trim().is_empty() {
        problems.insert("body", "Text is required.");
    } else if body.encode_utf16().count() > 4000 {
        problems.insert("body", "Text must be 4,000 characters or fewer.");
    }

    problems
}

/// Shortcuts are stored in lowercase, so .NAD and .nad are the same shortcut.
pub fn normalize(shortcut: &str) -> String {
    shortcut.to_lowercase()
}

/// What a patient search with nothing to search by is told.
pub const NOTHING_TO_SEARCH: &str = "Enter a name, date of birth or MRN.";

/// A patient search's criteria, each trimmed, a field left empty taken as not given. The server checks the same ones,
/// with the same words, and has the last word (PatientSearchCriteria in src/Ehr.Domain/Patients): change both together.
/// Checked here first so that a search that can't run never leaves the computer.
#[derive(Debug, PartialEq)]
pub struct SearchCriteria {
    pub name: Option<String>,
    /// "yyyy-MM-dd".
    pub birthdate: Option<String>,
    pub mrn: Option<String>,
}

/// Why a search can't run as given, each with the field it is about: "criteria" when nothing was given, otherwise
/// "name", "birthdate" or "mrn".
pub type SearchProblems = Vec<(&'static str, String)>;

/// The criteria to search with, or why not. `today` is the UTC day as days since 1970 (`days_today`): a date of birth
/// may be a day past it, for the clinic's time zone, as on the server.
pub fn search_criteria(
    name: &str,
    birthdate: &str,
    mrn: &str,
    today: i64,
) -> Result<SearchCriteria, SearchProblems> {
    let given = |value: &str| Some(value.trim().to_owned()).filter(|value| !value.is_empty());
    let (name, birthdate, mrn) = (given(name), given(birthdate), given(mrn));
    if name.is_none() && birthdate.is_none() && mrn.is_none() {
        return Err(vec![("criteria", NOTHING_TO_SEARCH.to_owned())]);
    }
    let mut problems = SearchProblems::new();
    if let Some(name) = &name {
        // Lengths count UTF-16 units, as .NET does.
        let length = name.encode_utf16().count();
        if length < 2 {
            problems.push(("name", "Name must be at least 2 letters.".to_owned()));
        } else if length > 100 {
            problems.push(("name", "Name must be 100 characters or fewer.".to_owned()));
        } else if name.chars().any(char::is_control) {
            problems.push(("name", "Name contains an unsupported character.".to_owned()));
        }
    }
    if let Some(birthdate) = &birthdate {
        match days_of(birthdate) {
            None => problems.push((
                "birthdate",
                "Date of birth must be a full date, such as 1980-05-02.".to_owned(),
            )),
            Some(days) if days > today + 1 => {
                problems.push(("birthdate", "Date of birth must be in the past.".to_owned()))
            }
            Some(_) => {}
        }
    }
    if let Some(mrn) = &mrn {
        if mrn.encode_utf16().count() > 20 {
            problems.push(("mrn", "MRN must be 20 characters or fewer.".to_owned()));
        } else if mrn.chars().any(char::is_control) {
            problems.push(("mrn", "MRN contains an unsupported character.".to_owned()));
        }
    }
    if problems.is_empty() {
        Ok(SearchCriteria {
            name,
            birthdate,
            mrn,
        })
    } else {
        Err(problems)
    }
}

/// Today, by this computer's clock, in UTC, as days since 1970.
pub fn days_today() -> i64 {
    let seconds = std::time::SystemTime::now()
        .duration_since(std::time::UNIX_EPOCH)
        .map_or(0, |since| since.as_secs());
    i64::try_from(seconds / 86_400).unwrap_or(i64::MAX)
}

/// A full date, "yyyy-MM-dd" exactly, as days since 1970; none for anything else, or a day that doesn't exist.
pub fn days_of(date: &str) -> Option<i64> {
    let bytes = date.as_bytes();
    let digits = |range: std::ops::Range<usize>| {
        bytes[range.clone()]
            .iter()
            .all(u8::is_ascii_digit)
            .then(|| date[range].parse::<i64>().ok())
            .flatten()
    };
    if bytes.len() != 10 || bytes[4] != b'-' || bytes[7] != b'-' {
        return None;
    }
    let (year, month, day) = (digits(0..4)?, digits(5..7)?, digits(8..10)?);
    let leap = year % 4 == 0 && (year % 100 != 0 || year % 400 == 0);
    let length = match month {
        1 | 3 | 5 | 7 | 8 | 10 | 12 => 31,
        4 | 6 | 9 | 11 => 30,
        2 if leap => 29,
        2 => 28,
        _ => return None,
    };
    if year == 0 || day == 0 || day > length {
        return None;
    }
    // Days from 1970-01-01 to the date (the proleptic Gregorian calendar's civil-days algorithm).
    let (y, m) = if month <= 2 {
        (year - 1, month + 9)
    } else {
        (year, month - 3)
    };
    let era = y.div_euclid(400);
    let of_era = y - era * 400;
    let of_year = (153 * m + 2) / 5 + day - 1;
    let of_cycle = of_era * 365 + of_era / 4 - of_era / 100 + of_year;
    Some(era * 146_097 + of_cycle - 719_468)
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn a_good_phrase_has_no_problems() {
        assert!(check(".nad", "No acute distress.").is_empty());
        assert!(check(".A_b-9", "Text").is_empty());
    }

    #[test]
    fn shortcuts_follow_the_server_rules() {
        for shortcut in [
            "",
            "nad",
            ".",
            ".two words",
            ".semi;colon",
            &format!(".{}", "a".repeat(32)),
        ] {
            assert!(
                check(shortcut, "Text").contains_key("shortcut"),
                "{shortcut:?} should be refused"
            );
        }
    }

    #[test]
    fn the_text_is_required_and_limited() {
        assert_eq!(check(".nad", "  ").get("body"), Some(&"Text is required."));
        assert!(check(".nad", &"a".repeat(4001)).contains_key("body"));
        assert!(check(".nad", &"a".repeat(4000)).is_empty());
    }

    /// A date of birth is "yyyy-MM-dd" exactly and a day that exists, as .NET's TryParseExact takes it.
    #[test]
    fn a_date_of_birth_is_a_full_date_that_exists() {
        assert_eq!(days_of("1970-01-01"), Some(0));
        assert_eq!(days_of("2000-03-01"), Some(11_017));
        assert_eq!(days_of("1969-12-31"), Some(-1));
        assert_eq!(days_of("2024-02-29"), Some(19_782));
        for not_a_date in [
            "2023-02-29",
            "1900-02-29",
            "1980-13-01",
            "1980-04-31",
            "1980-5-02",
            "80-05-02",
            "1980/05/02",
            "0000-01-01",
            "1980-05-02T00",
            "+980-05-02",
        ] {
            assert_eq!(days_of(not_a_date), None, "{not_a_date}");
        }
    }
}
