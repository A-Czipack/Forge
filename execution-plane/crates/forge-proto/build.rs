//! Generates the worker protocol client from `contracts/proto` at build time.
//! Nothing generated is committed (ADR-0002). `protox` compiles the `.proto` files
//! in pure Rust, so no `protoc` installation is needed.

use std::path::PathBuf;

fn main() -> Result<(), Box<dyn std::error::Error>> {
    let proto_root = PathBuf::from(env!("CARGO_MANIFEST_DIR")).join("../../../contracts/proto");
    let worker_proto = proto_root.join("forge/v1/worker.proto");
    println!("cargo:rerun-if-changed={}", proto_root.display());

    let descriptors = protox::compile([&worker_proto], [&proto_root])?;
    tonic_prost_build::configure()
        // Workers are gRPC clients only: the server lives in the .NET Control Plane.
        .build_server(false)
        .compile_fds(descriptors)?;
    Ok(())
}
