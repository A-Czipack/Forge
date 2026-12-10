//! Generates the worker protocol client from `contracts/proto` at build time.
//! Nothing generated is committed (ADR-0002). `protox` compiles the `.proto` files
//! in pure Rust, so no `protoc` installation is needed.

use std::path::PathBuf;

fn main() -> Result<(), Box<dyn std::error::Error>> {
    let proto_root = PathBuf::from(env!("CARGO_MANIFEST_DIR")).join("../../../contracts/proto");
    let worker_proto = proto_root.join("forge/v1/worker.proto");
    println!("cargo:rerun-if-changed={}", proto_root.display());

    let descriptors = protox::compile([&worker_proto], [&proto_root])?;
    // Workers are gRPC clients only: the server lives in the .NET Control Plane. The
    // `server` feature also generates the server side, for the fake Control Plane of tests.
    let build_server = std::env::var_os("CARGO_FEATURE_SERVER").is_some();
    tonic_prost_build::configure()
        .build_server(build_server)
        .compile_fds(descriptors)?;
    Ok(())
}
