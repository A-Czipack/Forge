//! The `csv.transform` handler: streams the input artifact through the transformation into a
//! new artifact (ADR-0009).

use anyhow::anyhow;
use forge_worker_sdk::{
    ArtifactClient, ArtifactError, CancellationToken, JobContext, JobError, JobHandler, async_trait,
};
use serde_json::{Value, json};
use tokio_util::io::SyncIoBridge;
use tracing::info;

use crate::payload::TransformSpec;
use crate::transform::{self, TransformError};

/// Job type handled.
pub const JOB_TYPE: &str = "csv.transform";
/// Media type of the output artifact.
pub const OUTPUT_CONTENT_TYPE: &str = "text/csv; charset=utf-8";
/// File name of the output artifact.
pub const OUTPUT_FILE_NAME: &str = "output.csv";

/// Handler of `csv.transform` jobs (execution-plane.md §5, F013).
///
/// Idempotent: each attempt writes a new output artifact, never changes the input, and its
/// result references only that artifact; an attempt replayed after a lost lease produces
/// another, identical artifact.
#[derive(Clone, Copy, Debug, Default)]
pub struct CsvTransformHandler;

#[async_trait]
impl JobHandler for CsvTransformHandler {
    fn job_type(&self) -> &'static str {
        JOB_TYPE
    }

    async fn handle(&self, ctx: JobContext, payload: Value) -> Result<Value, JobError> {
        transform_artifact(ctx.artifacts(), ctx.cancellation(), payload).await
    }
}

/// Executes one `csv.transform` attempt with this artifact client: reads the input artifact,
/// writes the transformed CSV to a new artifact and returns
/// `{ "output": "artifact://…", "rowsIn": n, "rowsOut": m }`.
///
/// Errors: invalid payload, unknown operation or column, malformed CSV, missing input are
/// fatal; network failures and Control Plane errors (`5xx`, `408`, `429`) are retryable. The
/// output artifact exists only when the attempt succeeds.
pub async fn transform_artifact(
    artifacts: &ArtifactClient,
    cancellation: &CancellationToken,
    payload: Value,
) -> Result<Value, JobError> {
    let spec =
        TransformSpec::parse(payload).map_err(|error| JobError::fatal(error.code(), error))?;
    let input = artifacts
        .open_read(&spec.input)
        .await
        .map_err(input_error)?;
    let output = artifacts.create(OUTPUT_CONTENT_TYPE, Some(OUTPUT_FILE_NAME));

    // The CSV parser is synchronous: it runs on a blocking thread, the artifacts are bridged
    // to it as blocking readers and writers.
    let input = SyncIoBridge::new(input);
    let mut output = SyncIoBridge::new(output);
    let cancellation = cancellation.clone();
    let transformed = tokio::task::spawn_blocking(move || {
        let outcome = transform::run(input, &mut output, &spec, &cancellation);
        (outcome, output)
    })
    .await;
    let (outcome, output) = match transformed {
        Ok(transformed) => transformed,
        Err(error) if error.is_panic() => std::panic::resume_unwind(error.into_panic()),
        Err(error) => {
            return Err(JobError::retryable(
                "transform_aborted",
                anyhow!(error).context("the transformation did not end"),
            ));
        }
    };
    let output = output.into_inner();

    let stats = match outcome {
        Ok(stats) => stats,
        // A write fails once the upload has ended: its reason is the outcome of the upload.
        Err(TransformError::Output(write_error)) => {
            return Err(match output.finish().await {
                Err(error) => output_error(error),
                Ok(_) => JobError::retryable(
                    "output_write_failed",
                    anyhow!(write_error).context("cannot write the output"),
                ),
            });
        }
        // Dropping `output` cuts the upload: no artifact is left.
        Err(error) => return Err(transform_error(error)),
    };
    let artifact = output.finish().await.map_err(output_error)?;
    info!(
        output = %artifact.uri,
        rows_in = stats.rows_in,
        rows_out = stats.rows_out,
        "CSV transformed"
    );
    Ok(json!({
        "output": artifact.uri,
        "rowsIn": stats.rows_in,
        "rowsOut": stats.rows_out,
    }))
}

fn input_error(error: ArtifactError) -> JobError {
    match error {
        ArtifactError::InvalidUri(_) => JobError::fatal(
            "invalid_payload",
            anyhow!(error).context("invalid payload: input"),
        ),
        ArtifactError::NotFound(_) => JobError::fatal("input_not_found", error),
        error => artifact_error("input_read_failed", "cannot read the input", error),
    }
}

fn output_error(error: ArtifactError) -> JobError {
    artifact_error("output_write_failed", "cannot write the output", error)
}

fn artifact_error(code: &'static str, context: &'static str, error: ArtifactError) -> JobError {
    let retryable = error.is_retryable();
    let error = anyhow!(error).context(context);
    if retryable {
        JobError::retryable(code, error)
    } else {
        JobError::fatal(code, error)
    }
}

fn transform_error(error: TransformError) -> JobError {
    let code = error.code();
    match error {
        TransformError::Input(_) | TransformError::Output(_) | TransformError::Cancelled => {
            JobError::retryable(code, error)
        }
        TransformError::UnknownColumn { .. }
        | TransformError::DuplicateColumn(_)
        | TransformError::Malformed { .. }
        | TransformError::InvalidEncoding { .. } => JobError::fatal(code, error),
    }
}
