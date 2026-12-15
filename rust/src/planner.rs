//! Turns a player's description of what they see into a memory-scan plan.
//!
//! The model only ever returns value types, numbers and filter names. Nothing
//! it says is used as an address or written to the target process.

use std::fmt;

use serde_json::Value;

use crate::ai::{AiError, ChatClient};
use crate::scanner::{parse_value, ScanFilter, ScanType};

pub const MAX_ATTEMPTS: usize = 3;
pub const MAX_VALUES: usize = 32;

#[derive(Debug)]
pub enum PlannerError {
    Ai(AiError),
    Plan(String),
}

impl fmt::Display for PlannerError {
    fn fmt(&self, f: &mut fmt::Formatter<'_>) -> fmt::Result {
        match self {
            PlannerError::Ai(e) => write!(f, "{e}"),
            PlannerError::Plan(m) => write!(f, "{m}"),
        }
    }
}

impl std::error::Error for PlannerError {}

impl From<AiError> for PlannerError {
    fn from(value: AiError) -> Self {
        PlannerError::Ai(value)
    }
}

#[derive(Clone, Debug)]
pub struct ScanAttempt {
    pub mode: String,
    pub stype: ScanType,
    pub values: Vec<String>,
    pub why: String,
}

impl ScanAttempt {
    pub fn describe(&self) -> String {
        let mode = if self.mode == "array" {
            "array"
        } else {
            "single"
        };
        let text = format!("{mode} {} [{}]", self.stype.name(), self.values.join(", "));
        if self.why.is_empty() {
            text
        } else {
            format!("{text} - {}", self.why)
        }
    }
}

#[derive(Clone, Debug)]
pub struct ScanPlan {
    pub summary: String,
    pub attempts: Vec<ScanAttempt>,
    pub assumptions: Vec<String>,
    pub next_step_hint: String,
    pub raw: Value,
}

impl ScanPlan {
    pub fn describe(&self) -> String {
        let mut lines = vec![if self.summary.is_empty() {
            "Scan plan".to_string()
        } else {
            self.summary.clone()
        }];
        for (index, attempt) in self.attempts.iter().enumerate() {
            lines.push(format!("  {}. {}", index + 1, attempt.describe()));
        }
        for assumption in &self.assumptions {
            lines.push(format!("  assumption: {assumption}"));
        }
        if !self.next_step_hint.is_empty() {
            lines.push(format!("  next: {}", self.next_step_hint));
        }
        lines.join("\n")
    }
}

#[derive(Clone, Debug)]
pub struct FilterDecision {
    pub filter: ScanFilter,
    pub values: Option<Vec<String>>,
    pub reason: String,
}

impl FilterDecision {
    pub fn describe(&self) -> String {
        let text = if self.filter == ScanFilter::Exact {
            format!(
                "exact = {}",
                self.values.as_deref().unwrap_or(&[]).join(", ")
            )
        } else {
            self.filter.to_string()
        };
        if self.reason.is_empty() {
            text
        } else {
            format!("{text} ({})", self.reason)
        }
    }
}

pub const SYSTEM_PROMPT: &str = r#"You plan scans for a Windows memory scanner (like Cheat Engine). The scanner
reads a running game's writable memory and finds addresses that hold values the
player can see. Supported value types: byte, int16, int32, int64, float, double.

Turn the player's description into at most three scan attempts, best first.

Rules:
- If several described values look like one record (health and max health, ammo
  and max ammo, gold plus nearby stats), prefer ONE contiguous "array" attempt
  listing them in the order the player described them, because games store such
  fields next to each other.
- Otherwise propose "single" attempts, one per described value.
- int32 suits most counters. Use float only when the player sees a decimal.
  Use int64 for very large numbers, and byte/int16 only for small bounded
  values (level, lives) when the description implies them.
- Never invent numbers the player did not give, and never propose addresses,
  pointers, writes or code changes.
- Keep assumptions short and factual: say which type or order you guessed.

Return only JSON with this shape:
{
  "summary": "one sentence",
  "assumptions": ["short note", "..."],
  "attempts": [
    {"mode": "array" or "single",
     "type": "byte"|"int16"|"int32"|"int64"|"float"|"double",
     "values": [number, ...],
     "why": "short reason"}
  ],
  "next_step_hint": "what to do after the first scan"
}
"#;

pub const NEXT_SYSTEM_PROMPT: &str = r#"You choose the next filtering pass for a Windows memory scan.

The player has a list of candidate addresses that all held the values from the
first scan. They now describe how the game's display changed. Pick exactly one
filter:
- "exact": the player gives the new number, read on screen.
- "increased" / "decreased": the number moved up or down but is unreadable.
- "changed" / "unchanged": only whether it moved is known.

For "exact" you must return every value of the tracked record in "values"
(one number for a single value, all elements for an array scan).
For the relative filters "values" must be null or absent.

Return only JSON:
{"filter": "exact"|"increased"|"decreased"|"changed"|"unchanged",
 "values": [number, ...] or null,
 "reason": "one short sentence"}
"#;

fn coerce_number(stype: ScanType, raw: &Value) -> Result<String, String> {
    if raw.is_boolean() || raw.is_null() {
        return Err("values must be numbers".to_string());
    }
    let text = if let Some(s) = raw.as_str() {
        s.trim().replace(',', "").replace('_', "")
    } else if let Some(i) = raw.as_i64() {
        i.to_string()
    } else if let Some(u) = raw.as_u64() {
        u.to_string()
    } else if let Some(f) = raw.as_f64() {
        if stype.is_float() {
            format!("{f}")
        } else {
            if f.fract() != 0.0 {
                return Err(format!("{f} is not an integer for {}", stype.name()));
            }
            format!("{}", f as i64)
        }
    } else {
        return Err(format!("unsupported value {raw}"));
    };
    if text.is_empty() {
        return Err("empty value".to_string());
    }
    parse_value(stype, &text)?;
    Ok(text)
}

fn as_text(value: Option<&Value>, name: &str) -> Result<String, String> {
    match value {
        None | Some(Value::Null) => Ok(String::new()),
        Some(Value::String(s)) => Ok(s.trim().to_string()),
        Some(other) => Err(format!("\"{name}\" must be a string, got {other}")),
    }
}

fn as_text_list(value: Option<&Value>, _name: &str) -> Result<Vec<String>, String> {
    match value {
        None | Some(Value::Null) => Ok(Vec::new()),
        Some(Value::Array(items)) => Ok(items
            .iter()
            .filter_map(|v| v.as_str())
            .map(|s| s.trim().to_string())
            .filter(|s| !s.is_empty())
            .collect()),
        Some(other) => Err(format!("expected a list of strings, got {other}")),
    }
}

pub struct Planner<'a> {
    client: &'a dyn ChatClient,
}

impl<'a> Planner<'a> {
    pub fn new(client: &'a dyn ChatClient) -> Self {
        Planner { client }
    }

    pub fn plan_scan(
        &self,
        description: &str,
        process_name: Option<&str>,
    ) -> Result<ScanPlan, PlannerError> {
        let description = description.trim();
        if description.is_empty() {
            return Err(PlannerError::Plan(
                "Describe what you see in the game, e.g. \"gold 4200, ammo 30 out of 120, health 75/100\".".to_string(),
            ));
        }
        let user = format!(
            "Process: {}\nPlayer description:\n{}",
            process_name.unwrap_or("unknown process"),
            description
        );
        let data = self.client.chat_json(SYSTEM_PROMPT, &user, 900)?;
        match self.parse_plan(&data) {
            Ok(plan) => Ok(plan),
            Err(error) => {
                let repaired = self.repair(SYSTEM_PROMPT, &user, &data, &error)?;
                self.parse_plan(&repaired).map_err(PlannerError::Plan)
            }
        }
    }

    fn parse_plan(&self, data: &Value) -> Result<ScanPlan, String> {
        let summary = as_text(data.get("summary"), "summary")?;
        let assumptions = as_text_list(data.get("assumptions"), "assumptions")?;
        let next_step_hint = as_text(data.get("next_step_hint"), "next_step_hint")?;
        let raw_attempts = data
            .get("attempts")
            .and_then(|v| v.as_array())
            .ok_or_else(|| {
                "the plan contains no attempts - describe the numbers you can see".to_string()
            })?;
        if raw_attempts.is_empty() {
            return Err(
                "the plan contains no attempts - describe the numbers you can see".to_string(),
            );
        }
        if raw_attempts.len() > MAX_ATTEMPTS {
            return Err(format!("more than {MAX_ATTEMPTS} attempts"));
        }

        let mut attempts = Vec::new();
        for (index, item) in raw_attempts.iter().enumerate() {
            let number = index + 1;
            let object = item
                .as_object()
                .ok_or_else(|| format!("attempt {number} is not an object"))?;
            let raw_type = object.get("type").and_then(|v| v.as_str()).unwrap_or("");
            let stype = ScanType::parse(raw_type).map_err(|e| format!("attempt {number}: {e}"))?;

            let raw_values = object
                .get("values")
                .and_then(|v| v.as_array())
                .ok_or_else(|| format!("attempt {number} has no values"))?;
            if raw_values.is_empty() {
                return Err(format!("attempt {number} has no values"));
            }
            if raw_values.len() > MAX_VALUES {
                return Err(format!(
                    "attempt {number} lists {} values; the limit is {MAX_VALUES}",
                    raw_values.len()
                ));
            }
            let mut values = Vec::new();
            for raw in raw_values {
                values.push(coerce_number(stype, raw)?);
            }

            let mut mode = object
                .get("mode")
                .and_then(|v| v.as_str())
                .unwrap_or("")
                .trim()
                .to_ascii_lowercase();
            if mode.is_empty() {
                mode = if values.len() > 1 { "array" } else { "single" }.to_string();
            }
            if mode != "array" && mode != "single" {
                return Err(format!(
                    "attempt {number}: mode must be \"array\" or \"single\""
                ));
            }
            if mode == "array" && values.len() < 2 {
                return Err(format!(
                    "attempt {number}: an array needs at least two values"
                ));
            }
            if mode == "single" && values.len() != 1 {
                return Err(format!(
                    "attempt {number}: a single scan takes exactly one value"
                ));
            }
            let why = as_text(object.get("why"), "why")?;
            attempts.push(ScanAttempt {
                mode,
                stype,
                values,
                why,
            });
        }

        Ok(ScanPlan {
            summary,
            attempts,
            assumptions,
            next_step_hint,
            raw: data.clone(),
        })
    }

    pub fn plan_next(
        &self,
        description: &str,
        stype: ScanType,
        hit_count: usize,
        array_length: usize,
    ) -> Result<FilterDecision, PlannerError> {
        let description = description.trim();
        if description.is_empty() {
            return Err(PlannerError::Plan(
                "Describe how the value changed, e.g. \"spent 50 gold, now 4150\" or \"took damage\".".to_string(),
            ));
        }
        let user = format!(
            "Tracked type: {}\nValues per record: {}\nCandidate addresses left: {}\nPlayer description of the change:\n{}",
            stype.name(),
            array_length,
            hit_count,
            description
        );
        let data = self.client.chat_json(NEXT_SYSTEM_PROMPT, &user, 400)?;
        match self.parse_decision(&data, stype, array_length) {
            Ok(decision) => Ok(decision),
            Err(error) => {
                let repaired = self.repair(NEXT_SYSTEM_PROMPT, &user, &data, &error)?;
                self.parse_decision(&repaired, stype, array_length)
                    .map_err(PlannerError::Plan)
            }
        }
    }

    fn parse_decision(
        &self,
        data: &Value,
        stype: ScanType,
        array_length: usize,
    ) -> Result<FilterDecision, String> {
        let raw_filter = data.get("filter").and_then(|v| v.as_str()).unwrap_or("");
        let filter = ScanFilter::parse(raw_filter).map_err(|e| format!("invalid filter: {e}"))?;
        let reason = as_text(data.get("reason"), "reason")?;
        if filter == ScanFilter::Exact {
            let raw_values = match data.get("values") {
                Some(Value::Array(items)) if !items.is_empty() => items.clone(),
                _ => match data.get("value") {
                    Some(Value::Null) | None => Vec::new(),
                    Some(single) => vec![single.clone()],
                },
            };
            if raw_values.is_empty() {
                return Err("an exact filter needs the new value(s)".to_string());
            }
            let mut values = Vec::new();
            for raw in &raw_values {
                values.push(coerce_number(stype, raw)?);
            }
            if values.len() != array_length {
                return Err(format!(
                    "this scan tracks {array_length} value(s) per record, but {} were returned",
                    values.len()
                ));
            }
            return Ok(FilterDecision {
                filter,
                values: Some(values),
                reason,
            });
        }
        match data.get("values") {
            None | Some(Value::Null) => {}
            Some(Value::Array(items)) if items.is_empty() => {}
            _ => return Err("relative filters must not return values".to_string()),
        }
        Ok(FilterDecision {
            filter,
            values: None,
            reason,
        })
    }

    fn repair(
        &self,
        system: &str,
        user: &str,
        previous: &Value,
        error: &str,
    ) -> Result<Value, PlannerError> {
        let previous_text = serde_json::to_string(previous).unwrap_or_else(|_| "{}".to_string());
        let preview: String = previous_text.chars().take(2000).collect();
        let repair = format!(
            "{user}\n\nYour previous answer was invalid: {error}\nPrevious JSON:\n{preview}\nReturn corrected JSON only, following the schema exactly."
        );
        Ok(self.client.chat_json(system, &repair, 900)?)
    }
}

/// Convenience for building a JSON value in tests.
pub fn _json(v: Value) -> Value {
    v
}

#[cfg(test)]
mod tests {
    use super::*;
    use serde_json::json;
    use std::cell::RefCell;
    use std::collections::VecDeque;

    struct FakeClient {
        replies: RefCell<VecDeque<Result<Value, AiError>>>,
        calls: RefCell<Vec<(String, String)>>,
    }

    impl FakeClient {
        fn new(replies: Vec<Value>) -> Self {
            FakeClient {
                replies: RefCell::new(replies.into_iter().map(Ok).collect()),
                calls: RefCell::new(Vec::new()),
            }
        }

        fn calls(&self) -> Vec<(String, String)> {
            self.calls.borrow().clone()
        }
    }

    impl ChatClient for FakeClient {
        fn chat_json(&self, system: &str, user: &str, _max_tokens: u32) -> Result<Value, AiError> {
            self.calls
                .borrow_mut()
                .push((system.to_string(), user.to_string()));
            self.replies
                .borrow_mut()
                .pop_front()
                .unwrap_or_else(|| Err(AiError::new("FakeClient ran out of replies")))
        }
    }

    fn good_plan() -> Value {
        json!({
            "summary": "Scan the player record as one array.",
            "assumptions": ["int32 fields"],
            "attempts": [{
                "mode": "array",
                "type": "int32",
                "values": [75, 100, 30, 120, 4200],
                "why": "fields sit together"
            }],
            "next_step_hint": "spend gold, then filter"
        })
    }

    #[test]
    fn parses_plan() {
        let client = FakeClient::new(vec![good_plan()]);
        let planner = Planner::new(&client);
        let plan = planner
            .plan_scan("health 75/100, ammo 30/120, gold 4200", Some("game.exe"))
            .unwrap();
        assert_eq!(plan.attempts.len(), 1);
        assert_eq!(plan.attempts[0].mode, "array");
        assert_eq!(plan.attempts[0].stype, ScanType::Int32);
        assert_eq!(
            plan.attempts[0].values,
            vec!["75", "100", "30", "120", "4200"]
        );
        let calls = client.calls();
        assert!(calls[0].1.contains("game.exe"));
        assert!(calls[0].1.contains("gold 4200"));
    }

    #[test]
    fn repairs_invalid_type() {
        let mut bad = good_plan();
        bad["attempts"][0]["type"] = json!("quadruple");
        let client = FakeClient::new(vec![bad, good_plan()]);
        let plan = Planner::new(&client).plan_scan("gold 4200", None).unwrap();
        assert_eq!(client.calls().len(), 2);
        assert!(client.calls()[1].1.to_lowercase().contains("invalid"));
        assert_eq!(plan.attempts[0].stype, ScanType::Int32);
    }

    #[test]
    fn repair_failure_is_plan_error() {
        let mut bad = good_plan();
        bad["attempts"][0]["values"] = json!([]);
        let client = FakeClient::new(vec![bad.clone(), bad]);
        let err = Planner::new(&client)
            .plan_scan("gold 4200", None)
            .unwrap_err();
        assert!(matches!(err, PlannerError::Plan(_)));
    }

    #[test]
    fn rejects_array_of_one() {
        let mut bad = good_plan();
        bad["attempts"][0]["values"] = json!([4200]);
        let client = FakeClient::new(vec![bad.clone(), bad]);
        let err = Planner::new(&client)
            .plan_scan("gold 4200", None)
            .unwrap_err();
        assert!(matches!(err, PlannerError::Plan(_)));
    }

    #[test]
    fn empty_description_does_not_call_model() {
        let client = FakeClient::new(vec![]);
        let err = Planner::new(&client).plan_scan("   ", None).unwrap_err();
        assert!(matches!(err, PlannerError::Plan(_)));
        assert!(client.calls().is_empty());
    }

    #[test]
    fn float_values_are_kept() {
        let reply = json!({
            "summary": "one",
            "attempts": [{"mode": "single", "type": "float", "values": [100.5], "why": "decimal"}]
        });
        let client = FakeClient::new(vec![reply]);
        let plan = Planner::new(&client)
            .plan_scan("stamina 100.5", None)
            .unwrap();
        assert_eq!(plan.attempts[0].stype, ScanType::Float);
        assert_eq!(plan.attempts[0].values, vec!["100.5"]);
    }

    #[test]
    fn out_of_range_value_is_repaired() {
        let mut bad = good_plan();
        bad["attempts"][0]["type"] = json!("byte");
        bad["attempts"][0]["values"] = json!([4200]);
        let client = FakeClient::new(vec![bad, good_plan()]);
        let plan = Planner::new(&client).plan_scan("gold 4200", None).unwrap();
        assert_eq!(plan.attempts[0].stype, ScanType::Int32);
    }

    #[test]
    fn rejects_too_many_attempts() {
        let mut reply = good_plan();
        reply["attempts"] = json!([
            {"mode":"single","type":"int32","values":[1],"why":""},
            {"mode":"single","type":"int32","values":[2],"why":""},
            {"mode":"single","type":"int32","values":[3],"why":""},
            {"mode":"single","type":"int32","values":[4],"why":""}
        ]);
        let client = FakeClient::new(vec![reply.clone(), reply]);
        let err = Planner::new(&client)
            .plan_scan("gold 4200", None)
            .unwrap_err();
        assert!(matches!(err, PlannerError::Plan(_)));
    }

    fn next_decision(reply: Value, array_length: usize) -> Result<FilterDecision, PlannerError> {
        let client = FakeClient::new(vec![reply]);
        Planner::new(&client).plan_next(
            "spent 50 gold, now 4150",
            ScanType::Int32,
            12,
            array_length,
        )
    }

    #[test]
    fn exact_single() {
        let decision = next_decision(
            json!({"filter": "exact", "values": [4150], "reason": "read it"}),
            1,
        )
        .unwrap();
        assert_eq!(decision.filter, ScanFilter::Exact);
        assert_eq!(decision.values, Some(vec!["4150".to_string()]));
    }

    #[test]
    fn exact_accepts_singular_value() {
        let decision = next_decision(json!({"filter": "exact", "value": 4150}), 1).unwrap();
        assert_eq!(decision.values, Some(vec!["4150".to_string()]));
    }

    #[test]
    fn exact_array_needs_all_values() {
        let client = FakeClient::new(vec![
            json!({"filter": "exact", "values": [4150]}),
            json!({"filter": "exact", "values": [4150]}),
        ]);
        let err = Planner::new(&client)
            .plan_next("spent 50", ScanType::Int32, 5, 2)
            .unwrap_err();
        assert!(matches!(err, PlannerError::Plan(_)));
    }

    #[test]
    fn relative_filter() {
        let decision = next_decision(
            json!({"filter": "decreased", "values": null, "reason": "lost health"}),
            1,
        )
        .unwrap();
        assert_eq!(decision.filter, ScanFilter::Decreased);
        assert!(decision.values.is_none());
    }

    #[test]
    fn relative_filter_rejects_values() {
        let client = FakeClient::new(vec![
            json!({"filter": "changed", "values": [1]}),
            json!({"filter": "changed", "values": [1]}),
        ]);
        let err = Planner::new(&client)
            .plan_next("took damage", ScanType::Int32, 5, 1)
            .unwrap_err();
        assert!(matches!(err, PlannerError::Plan(_)));
    }

    #[test]
    fn unknown_filter() {
        let client = FakeClient::new(vec![
            json!({"filter": "sideways"}),
            json!({"filter": "sideways"}),
        ]);
        let err = Planner::new(&client)
            .plan_next("took damage", ScanType::Int32, 5, 1)
            .unwrap_err();
        assert!(matches!(err, PlannerError::Plan(_)));
    }
}
