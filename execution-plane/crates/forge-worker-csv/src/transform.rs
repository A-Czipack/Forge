//! The transformation itself: reads the input CSV record by record and writes the output as it
//! goes, so that memory does not depend on the size of the file. Blocking I/O: it runs on a
//! blocking thread (see `handler`).

use std::cell::{Cell, RefCell};
use std::collections::HashSet;
use std::io::{self, Cursor, Read, Write};
use std::rc::Rc;

use csv::{QuoteStyle, StringRecord, Terminator};
use tokio_util::sync::CancellationToken;

use crate::payload::{Condition, Operation, TransformSpec};

/// UTF-8 byte order mark, ignored at the start of the input.
const BOM: [u8; 3] = [0xEF, 0xBB, 0xBF];
/// Buffers of the CSV reader and writer.
const BUFFER_SIZE: usize = 64 * 1024;
/// Last bytes of the input kept to place errors on their line: more than the reader buffers.
const RECENT_BYTES: usize = 2 * BUFFER_SIZE;
/// Rows read between two checks of the cancellation, and between two reports of the progress.
const ROWS_BETWEEN_CANCELLATION_CHECKS: u64 = 1024;

/// Counts of a transformation; the header is not a row.
#[derive(Clone, Copy, Debug, Default, PartialEq, Eq)]
pub(crate) struct Stats {
    pub rows_in: u64,
    pub rows_out: u64,
}

/// Why a transformation failed.
#[derive(Debug, thiserror::Error)]
pub(crate) enum TransformError {
    /// An operation names a column that does not exist at its step.
    #[error("operations[{operation}]: unknown column '{column}', the columns are: {available}")]
    UnknownColumn {
        operation: usize,
        column: String,
        available: String,
    },
    /// Two columns would have the same name.
    #[error("{0}")]
    DuplicateColumn(String),
    /// A record of the input is not valid CSV.
    #[error("malformed CSV at line {line}: {reason}")]
    Malformed { line: u64, reason: String },
    /// A record of the input is not valid UTF-8.
    #[error("invalid UTF-8 at line {line}: {reason}")]
    InvalidEncoding { line: u64, reason: String },
    /// Reading the input failed.
    #[error("cannot read the input")]
    Input(#[source] io::Error),
    /// Writing the output failed.
    #[error("cannot write the output")]
    Output(#[source] io::Error),
    /// The attempt was cancelled.
    #[error("the transformation was cancelled")]
    Cancelled,
}

impl TransformError {
    /// Error code reported to the Control Plane.
    pub fn code(&self) -> &'static str {
        match self {
            Self::UnknownColumn { .. } => "unknown_column",
            Self::DuplicateColumn(_) => "duplicate_column",
            Self::Malformed { .. } => "malformed_csv",
            Self::InvalidEncoding { .. } => "invalid_encoding",
            Self::Input(_) => "input_read_failed",
            Self::Output(_) => "output_write_failed",
            Self::Cancelled => "cancelled",
        }
    }
}

/// What to write for each input row: the output columns (name, position in the input row) and
/// the filters (position in the input row, condition), all compiled against the header.
#[derive(Debug)]
struct Plan {
    columns: Vec<(String, usize)>,
    filters: Vec<(usize, Condition)>,
}

impl Plan {
    /// Applies the operations, in order, to the columns of the input.
    fn compile(header: Vec<String>, operations: &[Operation]) -> Result<Self, TransformError> {
        let mut seen = HashSet::new();
        if let Some(column) = header.iter().find(|column| !seen.insert(column.as_str())) {
            return Err(TransformError::DuplicateColumn(format!(
                "the header names the column '{column}' more than once"
            )));
        }

        let mut columns: Vec<(String, usize)> = header.into_iter().zip(0..).collect();
        let mut filters = Vec::new();
        let position = |columns: &[(String, usize)], operation: usize, column: &str| {
            columns
                .iter()
                .position(|(name, _)| name == column)
                .ok_or_else(|| TransformError::UnknownColumn {
                    operation,
                    column: column.to_owned(),
                    available: describe(columns),
                })
        };
        for (index, operation) in operations.iter().enumerate() {
            match operation {
                Operation::Select { columns: selected } => {
                    columns = selected
                        .iter()
                        .map(|name| Ok(columns[position(&columns, index, name)?].clone()))
                        .collect::<Result<_, TransformError>>()?;
                }
                Operation::Rename { from, to } => {
                    let renamed = position(&columns, index, from)?;
                    if from != to && columns.iter().any(|(name, _)| name == to) {
                        return Err(TransformError::DuplicateColumn(format!(
                            "operations[{index}]: cannot rename '{from}' to '{to}', a column already has this name"
                        )));
                    }
                    columns[renamed].0.clone_from(to);
                }
                Operation::Filter { column, condition } => {
                    let filtered = columns[position(&columns, index, column)?].1;
                    filters.push((filtered, condition.clone()));
                }
            }
        }
        Ok(Self { columns, filters })
    }

    fn keeps(&self, row: &StringRecord) -> bool {
        self.filters
            .iter()
            .all(|(column, condition)| condition.matches(&row[*column]))
    }
}

fn describe(columns: &[(String, usize)]) -> String {
    if columns.is_empty() {
        return "(none)".to_owned();
    }
    columns
        .iter()
        .map(|(name, _)| format!("'{name}'"))
        .collect::<Vec<_>>()
        .join(", ")
}

/// Transforms the CSV read from `input` as `spec` says, writing the result to `output`.
/// Stops with [`TransformError::Cancelled`] soon after `cancellation` is cancelled.
///
/// Calls `on_progress` with the rows read so far and the bytes read from `input` (its byte
/// order mark included, and what the reader buffers ahead) every
/// [`ROWS_BETWEEN_CANCELLATION_CHECKS`] rows, then once at the end of the input.
pub(crate) fn run(
    input: impl Read,
    output: impl Write,
    spec: &TransformSpec,
    cancellation: &CancellationToken,
    mut on_progress: impl FnMut(u64, u64),
) -> Result<Stats, TransformError> {
    let bytes_read = Rc::new(Cell::new(0));
    let input = Counted {
        inner: input,
        read: Rc::clone(&bytes_read),
    };
    let recent = Rc::new(RefCell::new(RecentBytes::default()));
    let input = Tracked {
        inner: skip_bom(input).map_err(TransformError::Input)?,
        recent: Rc::clone(&recent),
    };
    let mut reader = Records {
        reader: csv::ReaderBuilder::new()
            .delimiter(spec.delimiter)
            .has_headers(false)
            .flexible(false)
            .buffer_capacity(BUFFER_SIZE)
            .from_reader(input),
        recent,
    };
    let mut writer = csv::WriterBuilder::new()
        .delimiter(spec.output_delimiter)
        .terminator(Terminator::CRLF)
        .quote_style(QuoteStyle::Necessary)
        .buffer_capacity(BUFFER_SIZE)
        .from_writer(output);

    let mut row = StringRecord::new();
    let mut stats = Stats::default();
    let has_first_record = reader.read(&mut row)?;
    let (header, mut pending_row) = match (has_first_record, spec.has_header) {
        (false, _) => (Vec::new(), false),
        (true, true) => (row.iter().map(str::to_owned).collect(), false),
        (true, false) => (
            (1..=row.len()).map(|n| format!("column{n}")).collect(),
            true,
        ),
    };
    let plan = Plan::compile(header, &spec.operations)?;
    if !plan.columns.is_empty() {
        writer
            .write_record(plan.columns.iter().map(|(name, _)| name))
            .map_err(write_error)?;
    }

    loop {
        if !pending_row && !reader.read(&mut row)? {
            break;
        }
        pending_row = false;
        stats.rows_in += 1;
        if stats.rows_in % ROWS_BETWEEN_CANCELLATION_CHECKS == 0 {
            if cancellation.is_cancelled() {
                return Err(TransformError::Cancelled);
            }
            on_progress(stats.rows_in, bytes_read.get());
        }
        if plan.keeps(&row) {
            write_row(&mut writer, &plan, &row)?;
            stats.rows_out += 1;
        }
    }
    on_progress(stats.rows_in, bytes_read.get());
    writer.flush().map_err(TransformError::Output)?;
    Ok(stats)
}

fn write_row(
    writer: &mut csv::Writer<impl Write>,
    plan: &Plan,
    row: &StringRecord,
) -> Result<(), TransformError> {
    if plan.columns.is_empty() {
        return Ok(());
    }
    writer
        .write_record(plan.columns.iter().map(|(_, column)| &row[*column]))
        .map_err(write_error)
}

/// The input without its UTF-8 byte order mark, if it has one.
fn skip_bom(mut input: impl Read) -> io::Result<impl Read> {
    let mut start = [0; BOM.len()];
    let mut read = 0;
    while read < start.len() {
        match input.read(&mut start[read..]) {
            Ok(0) => break,
            Ok(count) => read += count,
            Err(error) if error.kind() == io::ErrorKind::Interrupted => {}
            Err(error) => return Err(error),
        }
    }
    let skipped = if start[..read] == BOM { BOM.len() } else { 0 };
    let mut start = Cursor::new(start);
    start.set_position(skipped as u64);
    Ok(start.take((read - skipped) as u64).chain(input))
}

/// The records of the input, with the line of each error.
struct Records<R: Read> {
    reader: csv::Reader<Tracked<R>>,
    recent: Rc<RefCell<RecentBytes>>,
}

impl<R: Read> Records<R> {
    /// Reads the next record into `row`; `false` at the end of the input.
    fn read(&mut self, row: &mut StringRecord) -> Result<bool, TransformError> {
        // The parser ends a record on the CR of a CRLF and consumes the LF with the next
        // record: its line count, taken at the start of that record, misses this LF.
        let start = self.reader.position().byte();
        let pending_line_feed = self.recent.borrow().is_line_feed(start);
        self.reader.read_record(row).map_err(|error| {
            let pending_line_feed =
                pending_line_feed.or_else(|| self.recent.borrow().is_line_feed(start));
            read_error(error, u64::from(pending_line_feed == Some(true)))
        })
    }
}

/// The input, counting the bytes read from it.
struct Counted<R> {
    inner: R,
    read: Rc<Cell<u64>>,
}

impl<R: Read> Read for Counted<R> {
    fn read(&mut self, buf: &mut [u8]) -> io::Result<usize> {
        let count = self.inner.read(buf)?;
        self.read.set(self.read.get() + count as u64);
        Ok(count)
    }
}

/// The input, keeping its last bytes in [`RecentBytes`].
struct Tracked<R> {
    inner: R,
    recent: Rc<RefCell<RecentBytes>>,
}

impl<R: Read> Read for Tracked<R> {
    fn read(&mut self, buf: &mut [u8]) -> io::Result<usize> {
        let count = self.inner.read(buf)?;
        self.recent.borrow_mut().push(&buf[..count]);
        Ok(count)
    }
}

/// The last [`RECENT_BYTES`] bytes read from the input, by offset.
struct RecentBytes {
    bytes: Box<[u8]>,
    read: u64,
}

impl Default for RecentBytes {
    fn default() -> Self {
        Self {
            bytes: vec![0; RECENT_BYTES].into_boxed_slice(),
            read: 0,
        }
    }
}

impl RecentBytes {
    fn push(&mut self, mut bytes: &[u8]) {
        if bytes.len() > RECENT_BYTES {
            self.read += (bytes.len() - RECENT_BYTES) as u64;
            bytes = &bytes[bytes.len() - RECENT_BYTES..];
        }
        while !bytes.is_empty() {
            let at = self.index(self.read);
            let count = bytes.len().min(RECENT_BYTES - at);
            self.bytes[at..at + count].copy_from_slice(&bytes[..count]);
            self.read += count as u64;
            bytes = &bytes[count..];
        }
    }

    /// Whether the byte at `offset` is a line feed; `None` when it is not read yet or no
    /// longer kept.
    fn is_line_feed(&self, offset: u64) -> Option<bool> {
        let kept = self.read.saturating_sub(RECENT_BYTES as u64)..self.read;
        kept.contains(&offset)
            .then(|| self.bytes[self.index(offset)] == b'\n')
    }

    fn index(&self, offset: u64) -> usize {
        (offset % RECENT_BYTES as u64) as usize
    }
}

/// The error of a record of the input; its line is the one counted by the parser plus
/// `missed_lines`.
fn read_error(error: csv::Error, missed_lines: u64) -> TransformError {
    let line = error.position().map_or(0, csv::Position::line) + missed_lines;
    match error.kind() {
        csv::ErrorKind::Io(_) => TransformError::Input(io_error(error)),
        csv::ErrorKind::Utf8 { err, .. } => TransformError::InvalidEncoding {
            line,
            reason: format!("field {} is not valid UTF-8", err.field() + 1),
        },
        csv::ErrorKind::UnequalLengths {
            expected_len, len, ..
        } => TransformError::Malformed {
            line,
            reason: format!("{len} fields where the first line has {expected_len}"),
        },
        _ => TransformError::Malformed {
            line,
            reason: error.to_string(),
        },
    }
}

fn write_error(error: csv::Error) -> TransformError {
    TransformError::Output(io_error(error))
}

/// The I/O error of a CSV error, or the CSV error as an I/O error.
fn io_error(error: csv::Error) -> io::Error {
    if !matches!(error.kind(), csv::ErrorKind::Io(_)) {
        return io::Error::other(error);
    }
    match error.into_kind() {
        csv::ErrorKind::Io(error) => error,
        other => io::Error::other(format!("{other:?}")),
    }
}

/// Reads a whole CSV, for the tests: the fields of each record.
#[cfg(test)]
pub(crate) fn parse_records(csv: &[u8], delimiter: u8) -> Vec<Vec<String>> {
    csv::ReaderBuilder::new()
        .delimiter(delimiter)
        .has_headers(false)
        .flexible(true)
        .from_reader(csv)
        .byte_records()
        .map(|record: Result<csv::ByteRecord, _>| {
            record
                .unwrap()
                .iter()
                .map(|field| String::from_utf8(field.to_vec()).unwrap())
                .collect()
        })
        .collect()
}

#[cfg(test)]
mod tests {
    use serde_json::json;

    use super::*;

    const PEOPLE: &str = "id,name,country,email\r\n\
                          1,Jane,FR,jane@example.com\r\n\
                          2,John,DE,\r\n\
                          3,Ana,FR,ana@example.com\r\n\
                          4,Li,CN,li@example.com\r\n";

    /// The spec of a payload made of `formats` (`format` and `output`) and `operations`.
    fn spec(formats: serde_json::Value, operations: serde_json::Value) -> TransformSpec {
        let mut payload = json!({
            "input": "artifact://01a26039-0f03-7177-b170-d9abf7b1041d",
            "operations": operations,
        });
        if let serde_json::Value::Object(formats) = formats {
            for (key, value) in formats {
                payload[key] = value;
            }
        }
        TransformSpec::parse(payload).unwrap()
    }

    fn transform(
        input: &[u8],
        formats: serde_json::Value,
        operations: serde_json::Value,
    ) -> Result<(String, Stats), TransformError> {
        let mut output = Vec::new();
        let stats = run(
            input,
            &mut output,
            &spec(formats, operations),
            &CancellationToken::new(),
            |_, _| {},
        )?;
        Ok((String::from_utf8(output).unwrap(), stats))
    }

    fn ok(input: &str, operations: serde_json::Value) -> (String, Stats) {
        transform(input.as_bytes(), json!({}), operations).unwrap()
    }

    fn failure(input: &str, operations: serde_json::Value) -> TransformError {
        transform(input.as_bytes(), json!({}), operations).unwrap_err()
    }

    #[test]
    fn without_operations_copies_the_input() {
        let (output, stats) = ok(PEOPLE, json!([]));

        assert_eq!(output, PEOPLE);
        assert_eq!(
            stats,
            Stats {
                rows_in: 4,
                rows_out: 4
            }
        );
    }

    #[test]
    fn select_keeps_and_orders_the_columns() {
        let (output, stats) = ok(
            PEOPLE,
            json!([{ "op": "select", "columns": ["country", "id"] }]),
        );

        assert_eq!(output, "country,id\r\nFR,1\r\nDE,2\r\nFR,3\r\nCN,4\r\n");
        assert_eq!(stats.rows_out, 4);
    }

    #[test]
    fn select_of_an_unknown_column_fails_and_lists_the_columns() {
        let error = failure(
            PEOPLE,
            json!([{ "op": "select", "columns": ["id", "unknown"] }]),
        );

        assert_eq!(error.code(), "unknown_column");
        let message = error.to_string();
        assert!(message.contains("operations[0]"), "{message}");
        assert!(message.contains("'unknown'"), "{message}");
        assert!(
            message.contains("'id', 'name', 'country', 'email'"),
            "{message}"
        );
    }

    #[test]
    fn rename_renames_a_column() {
        let (output, _) = ok(
            "id,name\r\n1,Jane\r\n",
            json!([{ "op": "rename", "from": "name", "to": "fullName" }]),
        );

        assert_eq!(output, "id,fullName\r\n1,Jane\r\n");
    }

    #[test]
    fn rename_to_its_own_name_changes_nothing() {
        let (output, _) = ok(
            "id,name\r\n1,Jane\r\n",
            json!([{ "op": "rename", "from": "name", "to": "name" }]),
        );

        assert_eq!(output, "id,name\r\n1,Jane\r\n");
    }

    #[test]
    fn rename_to_an_existing_name_is_a_duplicate_column() {
        let error = failure(
            "id,name\r\n1,Jane\r\n",
            json!([{ "op": "rename", "from": "name", "to": "id" }]),
        );

        assert_eq!(error.code(), "duplicate_column");
        assert!(error.to_string().contains("'id'"), "{error}");
    }

    #[test]
    fn rename_of_an_unknown_column_fails() {
        let error = failure(
            "id,name\r\n1,Jane\r\n",
            json!([{ "op": "rename", "from": "nom", "to": "fullName" }]),
        );

        assert_eq!(error.code(), "unknown_column");
    }

    #[test]
    fn filter_equals_keeps_the_matching_rows() {
        let (output, stats) = ok(
            PEOPLE,
            json!([{ "op": "filter", "column": "country", "equals": "FR" }]),
        );

        assert_eq!(
            output,
            "id,name,country,email\r\n1,Jane,FR,jane@example.com\r\n3,Ana,FR,ana@example.com\r\n"
        );
        assert_eq!(
            stats,
            Stats {
                rows_in: 4,
                rows_out: 2
            }
        );
    }

    #[test]
    fn filter_not_equals_contains_and_is_empty() {
        let ids = |operations| {
            let (output, _) = ok(PEOPLE, operations);
            parse_records(output.as_bytes(), b',')
                .into_iter()
                .skip(1)
                .map(|row| row[0].clone())
                .collect::<Vec<_>>()
        };

        assert_eq!(
            ids(json!([{ "op": "filter", "column": "country", "notEquals": "FR" }])),
            ["2", "4"]
        );
        assert_eq!(
            ids(json!([{ "op": "filter", "column": "name", "contains": "n" }])),
            ["1", "2", "3"]
        );
        assert_eq!(
            ids(json!([{ "op": "filter", "column": "email", "isEmpty": true }])),
            ["2"]
        );
        assert_eq!(
            ids(json!([{ "op": "filter", "column": "email", "isEmpty": false }])),
            ["1", "3", "4"]
        );
    }

    #[test]
    fn filters_combine_as_and() {
        let (output, stats) = ok(
            PEOPLE,
            json!([
                { "op": "filter", "column": "country", "equals": "FR" },
                { "op": "filter", "column": "name", "contains": "J" }
            ]),
        );

        assert_eq!(
            output,
            "id,name,country,email\r\n1,Jane,FR,jane@example.com\r\n"
        );
        assert_eq!(stats.rows_out, 1);
    }

    #[test]
    fn filter_of_an_unknown_column_fails() {
        let error = failure(
            PEOPLE,
            json!([{ "op": "filter", "column": "city", "equals": "Paris" }]),
        );

        assert_eq!(error.code(), "unknown_column");
    }

    #[test]
    fn operations_apply_in_order() {
        let (output, stats) = ok(
            PEOPLE,
            json!([
                { "op": "select", "columns": ["id", "name", "country"] },
                { "op": "rename", "from": "name", "to": "fullName" },
                { "op": "filter", "column": "country", "equals": "FR" },
                { "op": "filter", "column": "fullName", "notEquals": "Ana" }
            ]),
        );

        assert_eq!(output, "id,fullName,country\r\n1,Jane,FR\r\n");
        assert_eq!(
            stats,
            Stats {
                rows_in: 4,
                rows_out: 1
            }
        );
    }

    #[test]
    fn an_operation_sees_the_columns_left_by_the_previous_ones() {
        let renamed = failure(
            PEOPLE,
            json!([
                { "op": "rename", "from": "name", "to": "fullName" },
                { "op": "filter", "column": "name", "equals": "Jane" }
            ]),
        );
        let dropped = failure(
            PEOPLE,
            json!([
                { "op": "select", "columns": ["id"] },
                { "op": "filter", "column": "country", "equals": "FR" }
            ]),
        );

        for error in [renamed, dropped] {
            assert_eq!(error.code(), "unknown_column");
            assert!(error.to_string().contains("operations[1]"), "{error}");
        }
    }

    #[test]
    fn a_filter_may_use_a_column_that_a_later_select_drops() {
        let (output, _) = ok(
            PEOPLE,
            json!([
                { "op": "filter", "column": "country", "equals": "DE" },
                { "op": "select", "columns": ["name"] }
            ]),
        );

        assert_eq!(output, "name\r\nJohn\r\n");
    }

    #[test]
    fn fields_with_delimiters_quotes_and_line_breaks_are_preserved() {
        let fields = [
            "plain",
            "with, comma",
            "with \"quotes\"",
            "line\nbreak",
            "crlf\r\nbreak",
            "",
            " spaces ",
            "\"",
            "é ü 😀",
        ];
        let mut input = Vec::new();
        {
            let mut writer = csv::WriterBuilder::new()
                .quote_style(QuoteStyle::Always)
                .from_writer(&mut input);
            writer.write_record(["id", "value"]).unwrap();
            for (id, field) in fields.iter().enumerate() {
                writer.write_record([&id.to_string(), *field]).unwrap();
            }
        }

        for (delimiter, output_delimiter) in [(",", ","), (",", ";"), (",", "\t")] {
            let (output, stats) = transform(
                &input,
                json!({ "format": { "delimiter": delimiter }, "output": { "delimiter": output_delimiter } }),
                json!([{ "op": "select", "columns": ["value", "id"] }]),
            )
            .unwrap();

            let records = parse_records(output.as_bytes(), output_delimiter.as_bytes()[0]);
            assert_eq!(records[0], ["value", "id"]);
            let values: Vec<_> = records[1..].iter().map(|row| row[0].as_str()).collect();
            assert_eq!(values, fields);
            assert_eq!(stats.rows_in, fields.len() as u64);
            assert_eq!(stats.rows_out, fields.len() as u64);
        }
    }

    #[test]
    fn the_output_quotes_only_when_needed() {
        let (output, _) = ok(
            "a,b,c\r\n\"plain\",\"x,y\",\"say \"\"hi\"\"\"\r\n",
            json!([]),
        );

        assert_eq!(output, "a,b,c\r\nplain,\"x,y\",\"say \"\"hi\"\"\"\r\n");
    }

    #[test]
    fn reads_other_delimiters_and_line_endings() {
        let (output, stats) = transform(
            b"id;name\n1;Jane\r\n2;\"A;B\"\n",
            json!({ "format": { "delimiter": ";" }, "output": { "delimiter": "," } }),
            json!([]),
        )
        .unwrap();

        assert_eq!(output, "id,name\r\n1,Jane\r\n2,A;B\r\n");
        assert_eq!(stats.rows_in, 2);
    }

    #[test]
    fn without_header_the_columns_are_column1_column2_and_so_on() {
        let (output, stats) = transform(
            b"1,Jane,FR\r\n2,John,DE\r\n",
            json!({ "format": { "hasHeader": false } }),
            json!([
                { "op": "filter", "column": "column3", "equals": "FR" },
                { "op": "select", "columns": ["column2", "column1"] }
            ]),
        )
        .unwrap();

        assert_eq!(output, "column2,column1\r\nJane,1\r\n");
        assert_eq!(
            stats,
            Stats {
                rows_in: 2,
                rows_out: 1
            }
        );
    }

    #[test]
    fn without_header_and_operations_the_output_gains_a_header() {
        let (output, stats) = transform(
            b"1,Jane\r\n",
            json!({ "format": { "hasHeader": false } }),
            json!([]),
        )
        .unwrap();

        assert_eq!(output, "column1,column2\r\n1,Jane\r\n");
        assert_eq!(stats.rows_in, 1);
    }

    #[test]
    fn a_header_alone_gives_a_header_alone() {
        let (output, stats) = ok("id,name\r\n", json!([]));

        assert_eq!(output, "id,name\r\n");
        assert_eq!(stats, Stats::default());
    }

    #[test]
    fn an_empty_input_gives_an_empty_output() {
        for has_header in [true, false] {
            let (output, stats) = transform(
                b"",
                json!({ "format": { "hasHeader": has_header } }),
                json!([]),
            )
            .unwrap();

            assert_eq!(output, "");
            assert_eq!(stats, Stats::default());
        }
        let error = failure("", json!([{ "op": "select", "columns": ["id"] }]));
        assert_eq!(error.code(), "unknown_column");
        assert!(error.to_string().contains("(none)"), "{error}");
    }

    #[test]
    fn ignores_a_utf8_byte_order_mark() {
        let mut input = BOM.to_vec();
        input.extend_from_slice(b"id,name\r\n1,Jane\r\n");

        let (output, _) = transform(
            &input,
            json!({}),
            json!([{ "op": "select", "columns": ["id"] }]),
        )
        .unwrap();

        assert_eq!(output, "id\r\n1\r\n");
    }

    #[test]
    fn a_byte_order_mark_alone_is_an_empty_input() {
        let (output, stats) = transform(&BOM, json!({}), json!([])).unwrap();

        assert_eq!(output, "");
        assert_eq!(stats, Stats::default());
    }

    #[test]
    fn short_inputs_without_byte_order_mark_are_kept_whole() {
        for (input, expected) in [("a", "a\r\n"), ("ab", "ab\r\n"), ("a\r\n1", "a\r\n1\r\n")] {
            let (output, _) = ok(input, json!([]));
            assert_eq!(output, expected);
        }
    }

    #[test]
    fn a_row_with_another_number_of_fields_is_malformed_csv_with_its_line() {
        let error = failure(
            "id,name\r\n1,Jane\r\n2,\"multi\r\nline\"\r\n3,John,extra\r\n",
            json!([]),
        );

        assert_eq!(error.code(), "malformed_csv");
        let message = error.to_string();
        assert!(message.contains("line 5"), "{message}");
        assert!(
            message.contains("3 fields where the first line has 2"),
            "{message}"
        );
    }

    #[test]
    fn error_lines_are_exact_with_lf_and_crlf_endings_and_far_in_the_file() {
        let line_of = |input: String| {
            let error = failure(&input, json!([]));
            assert_eq!(error.code(), "malformed_csv");
            error.to_string()
        };
        let rows = |count: usize, end: &str| {
            (0..count)
                .map(|row| format!("{row},\"text {row}\"{end}"))
                .collect::<String>()
        };

        assert!(line_of("a,b\n1,2\n3\n".to_owned()).contains("line 3"));
        assert!(line_of("a,b\r\n1,2\r\n3\r\n".to_owned()).contains("line 3"));
        assert!(line_of("a,b\n1,\"x\ny\"\n3\n".to_owned()).contains("line 4"));
        assert!(line_of("a,b\r1,2\r3\r".to_owned()).contains("line 1"));
        for end in ["\n", "\r\n"] {
            let input = format!("id,text{end}{}bad{end}", rows(100_000, end));
            let message = line_of(input);
            assert!(message.contains("line 100002"), "{message}");
        }
    }

    #[test]
    fn recent_bytes_tell_line_feeds_within_their_window() {
        let mut recent = RecentBytes::default();
        assert_eq!(recent.is_line_feed(0), None);

        recent.push(b"a\nb");
        assert_eq!(recent.is_line_feed(0), Some(false));
        assert_eq!(recent.is_line_feed(1), Some(true));
        assert_eq!(recent.is_line_feed(3), None);

        let mut chunk = vec![b'x'; RECENT_BYTES - 1];
        chunk[RECENT_BYTES - 2] = b'\n';
        recent.push(&chunk);
        assert_eq!(recent.is_line_feed(1), None);
        assert_eq!(recent.is_line_feed(2), Some(false));
        assert_eq!(recent.is_line_feed(RECENT_BYTES as u64 + 1), Some(true));

        recent.push(&vec![b'\n'; 3 * RECENT_BYTES]);
        let read = (4 * RECENT_BYTES + 2) as u64;
        assert_eq!(recent.is_line_feed(read - 1), Some(true));
        assert_eq!(recent.is_line_feed(read - RECENT_BYTES as u64), Some(true));
        assert_eq!(recent.is_line_feed(read - RECENT_BYTES as u64 - 1), None);
        assert_eq!(recent.is_line_feed(read), None);
    }

    #[test]
    fn a_duplicate_column_in_the_header_fails() {
        let error = failure("id,name,id\r\n1,Jane,2\r\n", json!([]));

        assert_eq!(error.code(), "duplicate_column");
        assert!(error.to_string().contains("'id'"), "{error}");
    }

    #[test]
    fn invalid_utf8_fails_with_its_line() {
        let error =
            transform(b"id,name\r\n1,Jane\r\n2,J\xffhn\r\n", json!({}), json!([])).unwrap_err();

        assert_eq!(error.code(), "invalid_encoding");
        let message = error.to_string();
        assert!(message.contains("line 3"), "{message}");
        assert!(message.contains("field 2"), "{message}");
    }

    #[test]
    fn a_failed_read_is_an_input_error() {
        struct Failing;
        impl Read for Failing {
            fn read(&mut self, _: &mut [u8]) -> io::Result<usize> {
                Err(io::Error::other("connection reset"))
            }
        }

        let error = run(
            Failing,
            Vec::new(),
            &spec(json!({}), json!([])),
            &CancellationToken::new(),
            |_, _| {},
        )
        .unwrap_err();

        assert_eq!(error.code(), "input_read_failed");
    }

    #[test]
    fn a_failed_write_is_an_output_error() {
        struct Failing;
        impl Write for Failing {
            fn write(&mut self, _: &[u8]) -> io::Result<usize> {
                Err(io::Error::other("upload refused"))
            }
            fn flush(&mut self) -> io::Result<()> {
                Err(io::Error::other("upload refused"))
            }
        }

        let error = run(
            PEOPLE.as_bytes(),
            Failing,
            &spec(json!({}), json!([])),
            &CancellationToken::new(),
            |_, _| {},
        )
        .unwrap_err();

        assert_eq!(error.code(), "output_write_failed");
    }

    /// The progress reports (rows read, bytes read) of a transformation of `input`.
    fn progress_of(input: &[u8]) -> Vec<(u64, u64)> {
        let mut reports = Vec::new();
        run(
            input,
            io::sink(),
            &spec(json!({}), json!([])),
            &CancellationToken::new(),
            |rows, bytes| reports.push((rows, bytes)),
        )
        .unwrap();
        reports
    }

    #[test]
    fn reports_its_progress_every_1024_rows_and_at_the_end() {
        let input = "\u{feff}id\r\n".to_owned() + &"1\r\n".repeat(2500);

        let reports = progress_of(input.as_bytes());

        let rows: Vec<u64> = reports.iter().map(|(rows, _)| *rows).collect();
        assert_eq!(rows, vec![1024, 2048, 2500]);
        assert!(reports.windows(2).all(|pair| pair[0].1 <= pair[1].1));
        // At the end, every byte is read, the byte order mark included.
        assert_eq!(
            reports.last().map(|(_, bytes)| *bytes),
            Some(input.len() as u64)
        );
    }

    #[test]
    fn an_empty_input_reports_its_end() {
        assert_eq!(progress_of(b""), vec![(0, 0)]);
    }

    #[test]
    fn stops_once_cancelled() {
        let cancellation = CancellationToken::new();
        cancellation.cancel();
        let input = "id\r\n".to_owned() + &"1\r\n".repeat(10_000);

        let error = run(
            input.as_bytes(),
            io::sink(),
            &spec(json!({}), json!([])),
            &cancellation,
            |_, _| {},
        )
        .unwrap_err();

        assert_eq!(error.code(), "cancelled");
    }
}
