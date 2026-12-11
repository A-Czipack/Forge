//! A fake of the artifact API of the Control Plane (`/api/v1/artifacts`), served in process
//! over TLS on 127.0.0.1 with a self-signed certificate trusted by the artifact client, as in
//! the SDK tests.

#![allow(dead_code, clippy::unwrap_used, clippy::expect_used)]

use std::collections::HashMap;
use std::net::SocketAddr;
use std::sync::atomic::{AtomicU64, Ordering};
use std::sync::{Arc, Mutex, MutexGuard};
use std::time::Duration;

use axum::body::Body;
use axum::extract::{DefaultBodyLimit, Path, State as AxumState};
use axum::http::header::{CONTENT_LENGTH, CONTENT_TYPE};
use axum::http::{HeaderMap, StatusCode};
use axum::response::{IntoResponse, Response};
use axum::routing::{get, post};
use bytes::Bytes;
use forge_worker_sdk::{ArtifactClient, CancellationToken, WorkerConfig};
use futures_util::StreamExt;
use serde_json::json;
use tokio::net::TcpListener;
use tokio::task::JoinHandle;
use tonic::service::Routes;
use tonic::transport::server::TcpIncoming;
use tonic::transport::{Identity, Server, ServerTlsConfig};

/// Longest wait of a test for something to happen.
pub const WAIT: Duration = Duration::from_secs(10);

/// An artifact stored by the fake.
#[derive(Clone, Debug)]
pub struct Stored {
    pub content_type: String,
    pub file_name: Option<String>,
    pub content: Vec<u8>,
}

/// An artifact whose content is generated while it is downloaded: `header`, then `block`
/// repeated `count` times, never held whole in memory.
#[derive(Clone, Debug)]
pub struct Generated {
    pub header: Bytes,
    pub block: Bytes,
    pub count: u64,
}

/// What the fake received and holds.
#[derive(Default)]
pub struct State {
    pub stored: HashMap<String, Stored>,
    pub downloads: usize,
    pub uploads_started: usize,
    pub uploads_ended: usize,
    /// Size and line feeds of the uploads counted without being stored.
    pub discarded: Vec<(u64, u64)>,
    generated: HashMap<String, Generated>,
    refuse_uploads: Option<StatusCode>,
    discard_uploads: bool,
}

struct Shared {
    state: Mutex<State>,
    ids: AtomicU64,
}

impl Shared {
    fn state(&self) -> MutexGuard<'_, State> {
        self.state.lock().unwrap()
    }

    /// A new artifact id: a UUID, as the artifact client expects.
    fn next_id(&self) -> String {
        let n = self.ids.fetch_add(1, Ordering::Relaxed) + 1;
        format!("00000000-0000-7000-8000-{n:012x}")
    }
}

pub struct FakeArtifacts {
    shared: Arc<Shared>,
    addr: SocketAddr,
    cert_pem: String,
    stopping: CancellationToken,
    server: JoinHandle<()>,
}

impl FakeArtifacts {
    pub async fn start() -> Self {
        let certificate = rcgen::generate_simple_self_signed(vec![
            "127.0.0.1".to_owned(),
            "localhost".to_owned(),
        ])
        .unwrap();
        let cert_pem = certificate.cert.pem();
        let identity = Identity::from_pem(&cert_pem, certificate.signing_key.serialize_pem());
        let listener = TcpListener::bind("127.0.0.1:0").await.unwrap();
        let addr = listener.local_addr().unwrap();
        let shared = Arc::new(Shared {
            state: Mutex::new(State::default()),
            ids: AtomicU64::new(0),
        });
        let routes = axum::Router::new()
            .route("/api/v1/artifacts", post(upload))
            .route("/api/v1/artifacts/{id}", get(download))
            .layer(DefaultBodyLimit::disable())
            .with_state(Arc::clone(&shared));
        let stopping = CancellationToken::new();
        let stopped = stopping.clone();
        let server = tokio::spawn(async move {
            Server::builder()
                .tls_config(ServerTlsConfig::new().identity(identity))
                .unwrap()
                .add_routes(Routes::from(routes))
                .serve_with_incoming_shutdown(
                    TcpIncoming::from(listener),
                    stopped.cancelled_owned(),
                )
                .await
                .unwrap();
        });
        Self {
            shared,
            addr,
            cert_pem,
            stopping,
            server,
        }
    }

    pub fn url(&self) -> String {
        format!("https://{}", self.addr)
    }

    /// Certificate of the fake, in PEM.
    pub fn ca_pem(&self) -> String {
        self.cert_pem.clone()
    }

    /// An artifact client of this fake.
    pub fn client(&self) -> ArtifactClient {
        client_of(&self.url(), self.cert_pem.as_bytes())
    }

    pub fn state(&self) -> MutexGuard<'_, State> {
        self.shared.state()
    }

    /// Stores an artifact; returns its reference.
    pub fn put(&self, content_type: &str, content: impl Into<Vec<u8>>) -> String {
        let id = self.shared.next_id();
        self.state().stored.insert(
            id.clone(),
            Stored {
                content_type: content_type.to_owned(),
                file_name: None,
                content: content.into(),
            },
        );
        format!("artifact://{id}")
    }

    /// Declares an artifact generated at download; returns its reference.
    pub fn put_generated(&self, generated: Generated) -> String {
        let id = self.shared.next_id();
        self.state().generated.insert(id.clone(), generated);
        format!("artifact://{id}")
    }

    /// The artifact `uri`, as stored.
    pub fn get(&self, uri: &str) -> Stored {
        let id = uri.strip_prefix("artifact://").unwrap();
        self.state().stored[id].clone()
    }

    /// Answers every upload with `status`, after reading it.
    pub fn refuse_uploads(&self, status: StatusCode) {
        self.state().refuse_uploads = Some(status);
    }

    /// Counts the uploads instead of storing them.
    pub fn discard_uploads(&self) {
        self.state().discard_uploads = true;
    }

    /// Waits until every upload started has ended (stored, refused or cut).
    pub async fn uploads_settled(&self) {
        let deadline = tokio::time::Instant::now() + WAIT;
        loop {
            {
                let state = self.state();
                if state.uploads_ended == state.uploads_started {
                    return;
                }
            }
            assert!(
                tokio::time::Instant::now() < deadline,
                "uploads still running after {WAIT:?}"
            );
            tokio::time::sleep(Duration::from_millis(20)).await;
        }
    }
}

impl Drop for FakeArtifacts {
    fn drop(&mut self) {
        self.stopping.cancel();
        self.server.abort();
    }
}

/// An artifact client of the Control Plane at `url`, trusting `ca_pem`.
pub fn client_of(url: &str, ca_pem: &[u8]) -> ArtifactClient {
    let config = WorkerConfig::new(url)
        .unwrap()
        .with_ca_certificate_pem(ca_pem.to_vec());
    ArtifactClient::new(&config).unwrap()
}

async fn upload(
    AxumState(shared): AxumState<Arc<Shared>>,
    headers: HeaderMap,
    body: Body,
) -> Response {
    let discard = {
        let mut state = shared.state();
        state.uploads_started += 1;
        state.discard_uploads
    };
    let response = receive(&shared, headers, body, discard).await;
    shared.state().uploads_ended += 1;
    response
}

async fn receive(shared: &Shared, headers: HeaderMap, body: Body, discard: bool) -> Response {
    let mut size = 0_u64;
    let mut line_feeds = 0_u64;
    let mut content = Vec::new();
    let mut stream = body.into_data_stream();
    while let Some(chunk) = stream.next().await {
        let Ok(chunk) = chunk else {
            return StatusCode::BAD_REQUEST.into_response();
        };
        size += chunk.len() as u64;
        if discard {
            line_feeds += bytecount(&chunk);
        } else {
            content.extend_from_slice(&chunk);
        }
    }
    if let Some(status) = shared.state().refuse_uploads {
        return (status, "refused by the fake").into_response();
    }

    let header = |name: &str| {
        headers
            .get(name)
            .and_then(|value| value.to_str().ok())
            .map(str::to_owned)
    };
    let content_type =
        header(CONTENT_TYPE.as_str()).unwrap_or_else(|| "application/octet-stream".to_owned());
    let id = shared.next_id();
    let response = json!({
        "id": id,
        "uri": format!("artifact://{id}"),
        "sizeBytes": size,
        "sha256": "0".repeat(64),
        "contentType": content_type,
    });
    {
        let mut state = shared.state();
        if discard {
            state.discarded.push((size, line_feeds));
        } else {
            state.stored.insert(
                id,
                Stored {
                    content_type,
                    file_name: header("x-forge-filename"),
                    content,
                },
            );
        }
    }
    (
        StatusCode::CREATED,
        [(CONTENT_TYPE, "application/json")],
        serde_json::to_vec(&response).unwrap(),
    )
        .into_response()
}

fn bytecount(chunk: &[u8]) -> u64 {
    chunk.iter().filter(|&&byte| byte == b'\n').count() as u64
}

async fn download(AxumState(shared): AxumState<Arc<Shared>>, Path(id): Path<String>) -> Response {
    let (stored, generated) = {
        let mut state = shared.state();
        state.downloads += 1;
        (
            state.stored.get(&id).cloned(),
            state.generated.get(&id).cloned(),
        )
    };
    if let Some(stored) = stored {
        return (
            StatusCode::OK,
            [(CONTENT_TYPE, stored.content_type)],
            stored.content,
        )
            .into_response();
    }
    let Some(generated) = generated else {
        return StatusCode::NOT_FOUND.into_response();
    };
    let header = generated.header.clone();
    let size = header.len() as u64 + generated.block.len() as u64 * generated.count;
    let blocks = futures_util::stream::iter(
        std::iter::once(header)
            .chain((0..generated.count).map(move |_| generated.block.clone()))
            .map(Ok::<_, std::io::Error>),
    );
    (
        StatusCode::OK,
        [
            (CONTENT_TYPE, "text/csv".to_owned()),
            (CONTENT_LENGTH, size.to_string()),
        ],
        Body::from_stream(blocks),
    )
        .into_response()
}

/// A block of whole CSV rows of about `size` bytes (`id,name,country,email,note`), and the
/// number of rows it holds.
pub fn rows_block(size: usize) -> (Bytes, u64) {
    const COUNTRIES: [&str; 4] = ["FR", "DE", "ES", "IT"];
    let mut block = String::with_capacity(size + 128);
    let mut rows = 0_u64;
    while block.len() < size.saturating_sub(128) {
        let country = COUNTRIES[(rows % 4) as usize];
        block.push_str(&format!(
            "{rows},name-{rows:08},{country},user{rows}@example.com,\"note, \"\"quoted\"\"\r\nnext line\"\r\n"
        ));
        rows += 1;
    }
    (Bytes::from(block), rows)
}

/// Header of [`rows_block`].
pub const ROWS_HEADER: &str = "id,name,country,email,note\r\n";
