//! Payload of a `csv.transform` job (execution-plane.md §5, F013), read and checked before any
//! byte of the input is read.

use serde::Deserialize;
use serde_json::Value;

/// Operations known by `csv.transform`.
const OPERATIONS: [&str; 3] = ["select", "rename", "filter"];

/// What a `csv.transform` job asks for.
#[derive(Clone, Debug, PartialEq, Eq)]
pub(crate) struct TransformSpec {
    /// Input artifact, `artifact://{id}`.
    pub input: String,
    /// Field delimiter of the input.
    pub delimiter: u8,
    /// Whether the first line of the input names the columns.
    pub has_header: bool,
    /// Operations, applied in order.
    pub operations: Vec<Operation>,
    /// Field delimiter of the output.
    pub output_delimiter: u8,
}

/// One step of the transformation.
#[derive(Clone, Debug, PartialEq, Eq)]
pub(crate) enum Operation {
    /// Keeps these columns, in this order.
    Select { columns: Vec<String> },
    /// Renames a column.
    Rename { from: String, to: String },
    /// Keeps the rows whose `column` satisfies `condition`.
    Filter {
        column: String,
        condition: Condition,
    },
}

/// Condition of a filter, on the text of a field.
#[derive(Clone, Debug, PartialEq, Eq)]
pub(crate) enum Condition {
    Equals(String),
    NotEquals(String),
    Contains(String),
    /// `true`: the field is empty; `false`: it is not.
    IsEmpty(bool),
}

impl Condition {
    /// Whether `field` satisfies the condition (textual, case-sensitive comparison).
    pub fn matches(&self, field: &str) -> bool {
        match self {
            Self::Equals(value) => field == value,
            Self::NotEquals(value) => field != value,
            Self::Contains(value) => field.contains(value.as_str()),
            Self::IsEmpty(empty) => field.is_empty() == *empty,
        }
    }
}

/// Why a payload is refused.
#[derive(Debug, thiserror::Error)]
pub(crate) enum PayloadError {
    /// The payload does not have the expected shape.
    #[error("invalid payload: {0}")]
    Invalid(String),
    /// An operation is not one of `select`, `rename`, `filter`.
    #[error(
        "operations[{index}]: unknown operation '{op}', expected one of: select, rename, filter"
    )]
    UnknownOperation { index: usize, op: String },
}

impl PayloadError {
    /// Error code reported to the Control Plane.
    pub fn code(&self) -> &'static str {
        match self {
            Self::Invalid(_) => "invalid_payload",
            Self::UnknownOperation { .. } => "unknown_operation",
        }
    }
}

#[derive(Deserialize)]
#[serde(deny_unknown_fields, rename_all = "camelCase")]
struct RawPayload {
    input: String,
    format: Option<RawFormat>,
    operations: Option<Vec<Value>>,
    output: Option<RawOutput>,
}

#[derive(Default, Deserialize)]
#[serde(deny_unknown_fields, rename_all = "camelCase")]
struct RawFormat {
    delimiter: Option<String>,
    has_header: Option<bool>,
    encoding: Option<String>,
}

#[derive(Default, Deserialize)]
#[serde(deny_unknown_fields, rename_all = "camelCase")]
struct RawOutput {
    delimiter: Option<String>,
}

#[derive(Deserialize)]
#[serde(
    tag = "op",
    rename_all = "camelCase",
    rename_all_fields = "camelCase",
    deny_unknown_fields
)]
enum RawOperation {
    Select {
        columns: Vec<String>,
    },
    Rename {
        from: String,
        to: String,
    },
    Filter {
        column: String,
        equals: Option<String>,
        not_equals: Option<String>,
        contains: Option<String>,
        is_empty: Option<bool>,
    },
}

impl TransformSpec {
    /// Reads and checks the payload of a job.
    pub fn parse(payload: Value) -> Result<Self, PayloadError> {
        let raw: RawPayload = serde_json::from_value(payload).map_err(invalid)?;
        let format = raw.format.unwrap_or_default();
        let delimiter = parse_delimiter("format.delimiter", format.delimiter.as_deref())?;
        if let Some(encoding) = &format.encoding
            && !(encoding.eq_ignore_ascii_case("utf-8") || encoding.eq_ignore_ascii_case("utf8"))
        {
            return Err(PayloadError::Invalid(format!(
                "format.encoding: '{encoding}' is not supported, only utf-8 is"
            )));
        }
        let output_delimiter = match raw.output.unwrap_or_default().delimiter {
            Some(output) => parse_delimiter("output.delimiter", Some(&output))?,
            None => delimiter,
        };
        let operations = raw
            .operations
            .unwrap_or_default()
            .into_iter()
            .enumerate()
            .map(|(index, operation)| parse_operation(index, operation))
            .collect::<Result<_, _>>()?;
        Ok(Self {
            input: raw.input,
            delimiter,
            has_header: format.has_header.unwrap_or(true),
            operations,
            output_delimiter,
        })
    }
}

/// A delimiter is one ASCII character, other than the quote and line breaks; `,` by default.
fn parse_delimiter(field: &str, delimiter: Option<&str>) -> Result<u8, PayloadError> {
    let Some(delimiter) = delimiter else {
        return Ok(b',');
    };
    match delimiter.as_bytes() {
        [byte] if byte.is_ascii() && !matches!(byte, b'"' | b'\r' | b'\n') => Ok(*byte),
        _ => Err(PayloadError::Invalid(format!(
            "{field}: '{}' must be one ASCII character other than '\"', CR and LF",
            delimiter.escape_debug()
        ))),
    }
}

fn parse_operation(index: usize, operation: Value) -> Result<Operation, PayloadError> {
    let invalid_at =
        |reason: String| PayloadError::Invalid(format!("operations[{index}]: {reason}"));
    let op = operation
        .as_object()
        .and_then(|object| object.get("op"))
        .and_then(Value::as_str)
        .ok_or_else(|| invalid_at("an object with an 'op' string is expected".to_owned()))?;
    if !OPERATIONS.contains(&op) {
        return Err(PayloadError::UnknownOperation {
            index,
            op: op.to_owned(),
        });
    }

    let operation: RawOperation =
        serde_json::from_value(operation).map_err(|error| invalid_at(error.to_string()))?;
    match operation {
        RawOperation::Select { columns } => {
            if columns.is_empty() {
                return Err(invalid_at("select needs at least one column".to_owned()));
            }
            if let Some(column) = first_duplicate(&columns) {
                return Err(invalid_at(format!("select lists '{column}' twice")));
            }
            Ok(Operation::Select { columns })
        }
        RawOperation::Rename { from, to } => Ok(Operation::Rename { from, to }),
        RawOperation::Filter {
            column,
            equals,
            not_equals,
            contains,
            is_empty,
        } => {
            let conditions = [
                equals.map(Condition::Equals),
                not_equals.map(Condition::NotEquals),
                contains.map(Condition::Contains),
                is_empty.map(Condition::IsEmpty),
            ];
            let mut conditions = conditions.into_iter().flatten();
            match (conditions.next(), conditions.next()) {
                (Some(condition), None) => Ok(Operation::Filter { column, condition }),
                _ => Err(invalid_at(
                    "filter needs exactly one of equals, notEquals, contains, isEmpty".to_owned(),
                )),
            }
        }
    }
}

fn first_duplicate(columns: &[String]) -> Option<&str> {
    let mut seen = std::collections::HashSet::new();
    columns
        .iter()
        .find(|column| !seen.insert(column.as_str()))
        .map(String::as_str)
}

fn invalid(error: serde_json::Error) -> PayloadError {
    PayloadError::Invalid(error.to_string())
}

#[cfg(test)]
mod tests {
    use serde_json::json;

    use super::*;

    const INPUT: &str = "artifact://01a26039-0f03-7177-b170-d9abf7b1041d";

    fn parse(payload: Value) -> Result<TransformSpec, PayloadError> {
        TransformSpec::parse(payload)
    }

    fn error(payload: Value) -> (String, String) {
        let error = parse(payload).unwrap_err();
        (error.code().to_owned(), error.to_string())
    }

    #[test]
    fn reads_a_complete_payload() {
        let spec = parse(json!({
            "input": INPUT,
            "format": { "delimiter": ";", "hasHeader": false, "encoding": "UTF-8" },
            "operations": [
                { "op": "select", "columns": ["id", "name", "country"] },
                { "op": "rename", "from": "name", "to": "fullName" },
                { "op": "filter", "column": "country", "equals": "FR" },
                { "op": "filter", "column": "id", "notEquals": "0" },
                { "op": "filter", "column": "name", "contains": "an" },
                { "op": "filter", "column": "name", "isEmpty": false }
            ],
            "output": { "delimiter": "\t" }
        }))
        .unwrap();

        assert_eq!(
            spec,
            TransformSpec {
                input: INPUT.to_owned(),
                delimiter: b';',
                has_header: false,
                operations: vec![
                    Operation::Select {
                        columns: vec!["id".into(), "name".into(), "country".into()]
                    },
                    Operation::Rename {
                        from: "name".into(),
                        to: "fullName".into()
                    },
                    Operation::Filter {
                        column: "country".into(),
                        condition: Condition::Equals("FR".into())
                    },
                    Operation::Filter {
                        column: "id".into(),
                        condition: Condition::NotEquals("0".into())
                    },
                    Operation::Filter {
                        column: "name".into(),
                        condition: Condition::Contains("an".into())
                    },
                    Operation::Filter {
                        column: "name".into(),
                        condition: Condition::IsEmpty(false)
                    },
                ],
                output_delimiter: b'\t',
            }
        );
    }

    #[test]
    fn applies_the_defaults() {
        for payload in [
            json!({ "input": INPUT }),
            json!({ "input": INPUT, "format": null, "operations": null, "output": null }),
            json!({ "input": INPUT, "format": {}, "operations": [], "output": {} }),
        ] {
            let spec = parse(payload).unwrap();
            assert_eq!(spec.delimiter, b',');
            assert!(spec.has_header);
            assert!(spec.operations.is_empty());
            assert_eq!(spec.output_delimiter, b',');
        }
    }

    #[test]
    fn the_output_delimiter_defaults_to_the_input_one() {
        let spec = parse(json!({ "input": INPUT, "format": { "delimiter": "|" } })).unwrap();

        assert_eq!(spec.output_delimiter, b'|');
    }

    #[test]
    fn refuses_a_payload_of_the_wrong_shape() {
        for payload in [
            json!({}),
            json!({ "input": 42 }),
            json!({ "input": INPUT, "format": { "hasHeader": "yes" } }),
            json!({ "input": INPUT, "operations": {} }),
            json!({ "input": INPUT, "unexpected": true }),
            json!({ "input": INPUT, "format": { "quote": "'" } }),
            json!({ "input": INPUT, "output": { "hasHeader": false } }),
        ] {
            let (code, message) = error(payload.clone());
            assert_eq!(code, "invalid_payload", "{payload}: {message}");
        }
    }

    #[test]
    fn a_delimiter_is_one_ascii_character_other_than_quote_and_line_breaks() {
        for delimiter in ["", ",,", "§", "\"", "\r", "\n"] {
            for payload in [
                json!({ "input": INPUT, "format": { "delimiter": delimiter } }),
                json!({ "input": INPUT, "output": { "delimiter": delimiter } }),
            ] {
                let (code, message) = error(payload);
                assert_eq!(code, "invalid_payload");
                assert!(message.contains("delimiter"), "{message}");
            }
        }
        for delimiter in [",", ";", "\t", "|", " "] {
            let spec = parse(json!({ "input": INPUT, "format": { "delimiter": delimiter } }));
            assert_eq!(spec.unwrap().delimiter, delimiter.as_bytes()[0]);
        }
    }

    #[test]
    fn only_utf8_is_supported() {
        for encoding in ["utf-8", "UTF-8", "utf8"] {
            assert!(parse(json!({ "input": INPUT, "format": { "encoding": encoding } })).is_ok());
        }
        let (code, message) = error(json!({ "input": INPUT, "format": { "encoding": "latin-1" } }));
        assert_eq!(code, "invalid_payload");
        assert!(message.contains("latin-1"), "{message}");
    }

    #[test]
    fn an_unknown_operation_has_its_own_code() {
        let (code, message) = error(json!({
            "input": INPUT,
            "operations": [{ "op": "select", "columns": ["a"] }, { "op": "sort", "column": "a" }]
        }));

        assert_eq!(code, "unknown_operation");
        assert!(message.contains("operations[1]"), "{message}");
        assert!(message.contains("'sort'"), "{message}");
    }

    #[test]
    fn refuses_invalid_operations() {
        for operation in [
            json!("select"),
            json!({ "columns": ["a"] }),
            json!({ "op": 1 }),
            json!({ "op": "select" }),
            json!({ "op": "select", "columns": [] }),
            json!({ "op": "select", "columns": ["a", "b", "a"] }),
            json!({ "op": "select", "columns": ["a"], "extra": 1 }),
            json!({ "op": "rename", "from": "a" }),
            json!({ "op": "filter", "column": "a" }),
            json!({ "op": "filter", "column": "a", "equals": "x", "contains": "y" }),
            json!({ "op": "filter", "column": "a", "equal": "x" }),
            json!({ "op": "filter", "column": "a", "isEmpty": "yes" }),
            json!({ "op": "filter", "equals": "x" }),
        ] {
            let payload = json!({ "input": INPUT, "operations": [operation.clone()] });
            let (code, message) = error(payload);
            assert_eq!(code, "invalid_payload", "{operation}: {message}");
            assert!(message.contains("operations[0]"), "{message}");
        }
    }

    #[test]
    fn conditions_compare_text() {
        assert!(Condition::Equals("FR".into()).matches("FR"));
        assert!(!Condition::Equals("FR".into()).matches("fr"));
        assert!(!Condition::Equals("FR".into()).matches(" FR"));
        assert!(Condition::NotEquals("FR".into()).matches("DE"));
        assert!(!Condition::NotEquals("FR".into()).matches("FR"));
        assert!(Condition::Contains("an".into()).matches("Jane"));
        assert!(!Condition::Contains("an".into()).matches("John"));
        assert!(Condition::Contains(String::new()).matches(""));
        assert!(Condition::IsEmpty(true).matches(""));
        assert!(!Condition::IsEmpty(true).matches(" "));
        assert!(Condition::IsEmpty(false).matches("x"));
        assert!(!Condition::IsEmpty(false).matches(""));
    }

    #[test]
    fn error_messages_name_the_payload_problem() {
        let (_, message) = error(json!({ "operations": [] }));

        assert!(message.contains("input"), "{message}");
    }
}
