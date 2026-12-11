//! F013 acceptance: a 1 GB file is transformed with less than 50 MB of resident memory.
//!
//! Alone in its test binary, so that no other test shares the process whose memory is
//! measured. The fake artifact API runs in the same process: it generates the input while it is
//! downloaded and counts the output without storing it, so the measure covers the worker and
//! the fake together.

#![allow(clippy::unwrap_used, clippy::expect_used)]

mod support;

use std::sync::Arc;
use std::sync::atomic::{AtomicBool, AtomicUsize, Ordering};
use std::time::{Duration, Instant};

use bytes::Bytes;
use forge_worker_csv::transform_artifact;
use forge_worker_sdk::CancellationToken;
use serde_json::json;
use support::{FakeArtifacts, Generated, ROWS_HEADER, rows_block};

const GIB: u64 = 1024 * 1024 * 1024;
const MAX_RESIDENT_BYTES: usize = 50 * 1000 * 1000;

/// Highest resident memory of the process, sampled every few milliseconds.
struct PeakMemory {
    peak: Arc<AtomicUsize>,
    stop: Arc<AtomicBool>,
    sampler: std::thread::JoinHandle<()>,
}

impl PeakMemory {
    fn start() -> Self {
        let peak = Arc::new(AtomicUsize::new(resident()));
        let stop = Arc::new(AtomicBool::new(false));
        let sampler = std::thread::spawn({
            let (peak, stop) = (Arc::clone(&peak), Arc::clone(&stop));
            move || {
                while !stop.load(Ordering::Relaxed) {
                    peak.fetch_max(resident(), Ordering::Relaxed);
                    std::thread::sleep(Duration::from_millis(5));
                }
            }
        });
        Self {
            peak,
            stop,
            sampler,
        }
    }

    fn stop(self) -> usize {
        self.stop.store(true, Ordering::Relaxed);
        self.sampler.join().unwrap();
        self.peak.load(Ordering::Relaxed).max(resident())
    }
}

fn resident() -> usize {
    memory_stats::memory_stats()
        .expect("the resident memory of the process is readable")
        .physical_mem
}

#[tokio::test(flavor = "multi_thread", worker_threads = 2)]
async fn a_1_gb_file_is_transformed_with_less_than_50_mb_of_resident_memory() {
    let fake = FakeArtifacts::start().await;
    fake.discard_uploads();
    let (block, rows_per_block) = rows_block(64 * 1024);
    let blocks = GIB.div_ceil(block.len() as u64);
    let size = ROWS_HEADER.len() as u64 + blocks * block.len() as u64;
    let input = fake.put_generated(Generated {
        header: Bytes::from_static(ROWS_HEADER.as_bytes()),
        block,
        count: blocks,
    });
    let payload = json!({
        "input": input,
        "operations": [
            { "op": "select", "columns": ["id", "name", "country"] },
            { "op": "rename", "from": "name", "to": "fullName" },
            { "op": "filter", "column": "country", "equals": "FR" }
        ],
        "output": { "delimiter": ";" }
    });
    let client = fake.client();
    let baseline = resident();
    let started = Instant::now();
    let memory = PeakMemory::start();

    let result = transform_artifact(&client, &CancellationToken::new(), payload, |_, _| {}).await;

    let peak = memory.stop();
    let result = result.unwrap();
    println!(
        "{size} bytes in {:?}; resident memory: {baseline} bytes before, {peak} bytes at most",
        started.elapsed()
    );
    assert!(size >= GIB);
    let rows_in = rows_per_block * blocks;
    // Rows are FR, DE, ES, IT in turn, from FR, in every block.
    let rows_out = rows_per_block.div_ceil(4) * blocks;
    assert_eq!(result["rowsIn"], json!(rows_in));
    assert_eq!(result["rowsOut"], json!(rows_out));
    let discarded = fake.state().discarded.clone();
    let [(_, line_feeds)] = discarded[..] else {
        panic!("one output expected, got {discarded:?}");
    };
    assert_eq!(line_feeds, rows_out + 1);
    assert!(
        peak < MAX_RESIDENT_BYTES,
        "resident memory reached {peak} bytes, {MAX_RESIDENT_BYTES} at most expected"
    );
}
