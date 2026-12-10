# syntax=docker/dockerfile:1
# CSV worker image (forge-worker-csv). Build context: repository root.
# rust-toolchain.toml is not copied: the image's stable toolchain is used as is.

FROM rust:1-slim-trixie AS build
WORKDIR /src
COPY contracts/ contracts/
COPY execution-plane/ execution-plane/
RUN --mount=type=cache,target=/usr/local/cargo/registry \
    --mount=type=cache,target=/src/execution-plane/target \
    cargo build --manifest-path execution-plane/Cargo.toml --release --locked -p forge-worker-csv \
    && cp execution-plane/target/release/forge-worker-csv /usr/local/bin/forge-worker-csv

FROM debian:trixie-slim AS runtime
RUN useradd --system --uid 10001 --no-create-home forge
COPY --from=build /usr/local/bin/forge-worker-csv /usr/local/bin/forge-worker-csv
USER forge
ENTRYPOINT ["forge-worker-csv"]
