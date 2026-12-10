//! Conversions between the Protobuf `Struct` of the worker protocol and `serde_json`.

use prost_types::value::Kind;
use prost_types::{ListValue, Struct, Value as ProtoValue};
use serde_json::{Map, Number, Value};

/// Largest integer a double represents exactly (2⁵³ − 1).
const MAX_SAFE_INTEGER: f64 = 9_007_199_254_740_991.0;

/// Converts a payload received from the Control Plane. A `Struct` only has doubles: a whole
/// number up to 2⁵³ in absolute value becomes a JSON integer, so that handlers can read it as
/// an integer; NaN and infinities become the strings `"NaN"`, `"Infinity"` and `"-Infinity"`,
/// as the Control Plane stores them.
pub(crate) fn struct_to_json(value: Struct) -> Map<String, Value> {
    value
        .fields
        .into_iter()
        .map(|(name, value)| (name, value_to_json(value)))
        .collect()
}

fn value_to_json(value: ProtoValue) -> Value {
    match value.kind {
        None | Some(Kind::NullValue(_)) => Value::Null,
        Some(Kind::NumberValue(number)) => number_to_json(number),
        Some(Kind::StringValue(text)) => Value::String(text),
        Some(Kind::BoolValue(flag)) => Value::Bool(flag),
        Some(Kind::StructValue(object)) => Value::Object(struct_to_json(object)),
        Some(Kind::ListValue(list)) => {
            Value::Array(list.values.into_iter().map(value_to_json).collect())
        }
    }
}

#[allow(clippy::cast_possible_truncation)] // A whole double up to 2⁵³ fits in an i64.
fn number_to_json(number: f64) -> Value {
    if number.is_finite() && number.fract() == 0.0 && number.abs() <= MAX_SAFE_INTEGER {
        return Value::from(number as i64);
    }
    Number::from_f64(number).map_or_else(
        || {
            Value::String(
                if number.is_nan() {
                    "NaN"
                } else if number > 0.0 {
                    "Infinity"
                } else {
                    "-Infinity"
                }
                .to_owned(),
            )
        },
        Value::Number,
    )
}

/// Converts a JSON object to send to the Control Plane. Numbers become doubles: an integer
/// beyond 2⁵³ in absolute value loses its precision.
pub(crate) fn json_to_struct(object: Map<String, Value>) -> Struct {
    Struct {
        fields: object
            .into_iter()
            .map(|(name, value)| (name, json_to_value(value)))
            .collect(),
    }
}

fn json_to_value(value: Value) -> ProtoValue {
    let kind = match value {
        Value::Null => Kind::NullValue(0),
        Value::Bool(flag) => Kind::BoolValue(flag),
        Value::Number(number) => Kind::NumberValue(number.as_f64().unwrap_or(f64::NAN)),
        Value::String(text) => Kind::StringValue(text),
        Value::Array(values) => Kind::ListValue(ListValue {
            values: values.into_iter().map(json_to_value).collect(),
        }),
        Value::Object(object) => Kind::StructValue(json_to_struct(object)),
    };
    ProtoValue { kind: Some(kind) }
}

#[cfg(test)]
mod tests {
    use serde_json::json;

    use super::*;

    fn round_trip(value: Value) -> Value {
        let Value::Object(object) = value else {
            panic!("an object is expected");
        };
        Value::Object(struct_to_json(json_to_struct(object)))
    }

    #[test]
    fn keeps_every_json_kind() {
        let value = json!({
            "null": null,
            "flag": true,
            "text": "héllo",
            "list": [1, "two", [3.5], {"four": false}],
            "nested": { "deep": { "deeper": [] } },
            "empty": {}
        });

        assert_eq!(round_trip(value.clone()), value);
    }

    #[test]
    fn whole_numbers_up_to_2_pow_53_become_integers() {
        let converted = round_trip(json!({
            "small": 3,
            "negative": -42,
            "zero": 0,
            "whole_double": 7.0,
            "largest": 9_007_199_254_740_991_i64,
            "fraction": 0.25,
            "beyond": 9_007_199_254_740_993_i64,
        }));

        assert_eq!(converted["small"].as_i64(), Some(3));
        assert_eq!(converted["negative"].as_i64(), Some(-42));
        assert_eq!(converted["zero"].as_u64(), Some(0));
        assert_eq!(converted["whole_double"].as_u64(), Some(7));
        assert_eq!(converted["largest"].as_i64(), Some(9_007_199_254_740_991));
        assert_eq!(converted["fraction"].as_f64(), Some(0.25));
        assert!(converted["beyond"].is_f64(), "{}", converted["beyond"]);
    }

    #[test]
    fn non_finite_numbers_become_strings() {
        let payload = Struct {
            fields: [
                ("nan", f64::NAN),
                ("plus", f64::INFINITY),
                ("minus", f64::NEG_INFINITY),
            ]
            .into_iter()
            .map(|(name, number)| {
                (
                    name.to_owned(),
                    ProtoValue {
                        kind: Some(Kind::NumberValue(number)),
                    },
                )
            })
            .collect(),
        };

        let converted = Value::Object(struct_to_json(payload));

        assert_eq!(
            converted,
            json!({ "nan": "NaN", "plus": "Infinity", "minus": "-Infinity" })
        );
    }

    #[test]
    fn a_value_without_kind_is_null() {
        let payload = Struct {
            fields: [("missing".to_owned(), ProtoValue { kind: None })]
                .into_iter()
                .collect(),
        };

        assert_eq!(
            Value::Object(struct_to_json(payload)),
            json!({ "missing": null })
        );
    }
}
