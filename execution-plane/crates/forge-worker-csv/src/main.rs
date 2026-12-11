//! Forge CSV worker: executes `csv.transform` jobs until Ctrl+C (SIGINT) or SIGTERM, then drains:
//! it finishes its jobs in progress within `FORGE_SHUTDOWN_GRACE` and gives back the others.
//!
//! Configuration from the environment: `FORGE_CONTROL_PLANE_URL`, `FORGE_CONTROL_PLANE_CA_CERT`,
//! `FORGE_WORKER_ID`, `FORGE_WORKER_CONCURRENCY`, `FORGE_CANCEL_GRACE`, `FORGE_SHUTDOWN_GRACE`
//! (execution-plane.md §6); log level from
//! `RUST_LOG` (default `info`).

use std::io::IsTerminal;

use anyhow::anyhow;
use forge_worker_csv::CsvTransformHandler;
use forge_worker_sdk::WorkerBuilder;
use tracing::info;
use tracing_subscriber::EnvFilter;

const VERSION: &str = env!("CARGO_PKG_VERSION");

#[tokio::main]
async fn main() -> anyhow::Result<()> {
    init_tracing()?;
    info!(version = VERSION, "forge-worker-csv starting");
    WorkerBuilder::from_env()?
        .version(VERSION)
        .handler(CsvTransformHandler)
        .run_until_shutdown()
        .await?;
    info!("forge-worker-csv stopped");
    Ok(())
}

/// Logs to stderr; the level is read from `RUST_LOG` (default `info`).
fn init_tracing() -> anyhow::Result<()> {
    let filter = EnvFilter::try_from_default_env().unwrap_or_else(|_| EnvFilter::new("info"));
    tracing_subscriber::fmt()
        .with_env_filter(filter)
        .with_writer(std::io::stderr)
        .with_ansi(std::io::stderr().is_terminal())
        .try_init()
        .map_err(|error| anyhow!(error))
}
