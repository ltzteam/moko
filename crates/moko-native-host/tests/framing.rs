use moko_native_host::{read_frame, validate_message, write_frame, PROTOCOL_VERSION};
use serde_json::json;

#[test]
fn native_messaging_frames_round_trip() {
    let payload = json!({
        "protocol_version": PROTOCOL_VERSION,
        "type": "observe",
        "request_id": "request-1"
    });
    let mut wire = Vec::new();
    write_frame(&mut wire, &payload).expect("write frame");

    let decoded = read_frame(&mut wire.as_slice())
        .expect("read frame")
        .expect("complete frame");
    assert_eq!(decoded, payload);
}

#[test]
fn incompatible_protocol_is_rejected() {
    let error = validate_message(&json!({"protocol_version": 999, "type": "observe"}))
        .expect_err("protocol must be checked");
    assert!(error.to_string().contains("protocol"));
}
