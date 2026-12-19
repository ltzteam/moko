use chrono::Utc;
use moko_desktop_core::{NativeBridge, ObservationTransport};
use moko_native_host::{read_frame, write_frame};
use moko_protocol::Observation;
use serde_json::json;
use std::os::unix::net::UnixStream;

#[tokio::test]
async fn native_bridge_returns_the_matching_page_observation() {
    let path = std::env::temp_dir().join(format!("moko-test-{}.sock", uuid::Uuid::new_v4()));
    let bridge = NativeBridge::listen(&path).expect("listen on test socket");
    let server_path = path.clone();
    let peer = std::thread::spawn(move || {
        let mut stream = UnixStream::connect(server_path).expect("connect native host");
        let request = read_frame(&mut stream)
            .expect("request frame")
            .expect("request");
        let request_id = request.get("request_id").cloned().expect("request id");
        let observation = Observation {
            url: "http://localhost/fixture".into(),
            title: "Fixture".into(),
            captured_at: Utc::now(),
            elements: Vec::new(),
            page_state: Default::default(),
            viewport: None,
            window: None,
            query: Default::default(),
            tab_id: None,
            storage: Default::default(),
        };
        write_frame(
            &mut stream,
            &json!({
                "type": "observation",
                "protocol_version": 1,
                "request_id": request_id,
                "observation": observation,
            }),
        )
        .expect("response frame");
    });

    for _ in 0..100 {
        if bridge.is_connected() {
            break;
        }
        std::thread::sleep(std::time::Duration::from_millis(5));
    }
    let observation = bridge.observe().await.expect("observation");
    assert_eq!(observation.url, "http://localhost/fixture");
    peer.join().expect("peer thread");
    let _ = std::fs::remove_file(path);
}
