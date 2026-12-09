//! Forge CSV worker.
//!
//! For now it only starts, logs its version and stops cleanly on Ctrl+C.
//! Job handling arrives with features F012 (SDK) and F013 (`csv.transform`).

use std::io::IsTerminal;

use anyhow::anyhow;
use tracing::info;
use tracing_subscriber::EnvFilter;

const VERSION: &str = env!("CARGO_PKG_VERSION");

#[tokio::main]
async fn main() -> anyhow::Result<()> {
    init_tracing()?;
    run(ctrl_c()).await
}

/// Runs the worker until `shutdown` completes.
async fn run(shutdown: impl Future<Output = anyhow::Result<()>>) -> anyhow::Result<()> {
    info!(version = VERSION, "forge-worker-csv started");
    shutdown.await?;
    info!("shutdown requested, forge-worker-csv stopped");
    Ok(())
}

/// Completes when the process receives Ctrl+C (SIGINT).
async fn ctrl_c() -> anyhow::Result<()> {
    tokio::signal::ctrl_c().await?;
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

#[cfg(test)]
mod tests {
    use std::time::Duration;

    use super::*;

    #[tokio::test]
    async fn stops_when_shutdown_is_requested() {
        let result = run(async { Ok(()) }).await;

        assert!(result.is_ok());
    }

    #[tokio::test]
    async fn keeps_running_until_shutdown_is_requested() {
        let (stop, stopped) = tokio::sync::oneshot::channel::<()>();
        let worker = tokio::spawn(run(async move {
            stopped.await?;
            Ok(())
        }));

        tokio::time::sleep(Duration::from_millis(50)).await;
        assert!(!worker.is_finished());

        stop.send(()).unwrap();
        let result = tokio::time::timeout(Duration::from_secs(5), worker).await;
        assert!(result.unwrap().unwrap().is_ok());
    }

    #[tokio::test]
    async fn propagates_shutdown_signal_errors() {
        let result = run(async { Err(anyhow!("signal handler failed")) }).await;

        assert!(result.is_err());
    }
}
