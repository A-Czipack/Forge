//! Forge CSV worker: the `csv.transform` job type (execution-plane.md §5, F013).
//!
//! The input artifact is read as a stream, record by record, transformed by the operations of
//! the payload (`select`, `rename`, `filter`, in order) and written as it goes to a new
//! artifact: memory does not depend on the size of the file.

mod handler;
mod payload;
mod transform;

pub use handler::{
    CsvTransformHandler, JOB_TYPE, OUTPUT_CONTENT_TYPE, OUTPUT_FILE_NAME, transform_artifact,
};
