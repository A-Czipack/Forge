//! The generated messages follow the contract and survive a binary round trip.

use forge_proto::forge::v1::{FailJobRequest, FailureKind, RegisterWorkerRequest};
use prost::Message;

#[test]
fn register_worker_request_round_trips() {
    let request = RegisterWorkerRequest {
        worker_id: "worker-1".to_owned(),
        job_types: vec!["csv.transform".to_owned()],
        max_concurrency: 4,
        version: "0.1.0".to_owned(),
        labels: [("zone".to_owned(), "eu-west".to_owned())].into(),
    };

    let decoded = RegisterWorkerRequest::decode(request.encode_to_vec().as_slice()).unwrap();

    assert_eq!(decoded, request);
}

#[test]
fn failure_kind_values_match_the_contract() {
    assert_eq!(FailureKind::Unspecified as i32, 0);
    assert_eq!(FailureKind::Retryable as i32, 1);
    assert_eq!(FailureKind::Fatal as i32, 2);
    assert_eq!(FailureKind::Cancelled as i32, 3);

    let request = FailJobRequest {
        kind: FailureKind::Fatal.into(),
        ..FailJobRequest::default()
    };
    assert_eq!(request.kind(), FailureKind::Fatal);
}
