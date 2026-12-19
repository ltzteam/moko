use moko_desktop_core::{native_manifest_value, EXTENSION_ID};
use std::path::Path;

#[test]
fn native_manifest_uses_the_stable_extension_id_and_absolute_host_path() {
    let manifest = native_manifest_value(Path::new("/Applications/Moko App/native host"));
    assert_eq!(manifest["path"], "/Applications/Moko App/native host");
    assert_eq!(
        manifest["allowed_origins"][0],
        format!("chrome-extension://{EXTENSION_ID}/")
    );
    assert_eq!(EXTENSION_ID.len(), 32);
}
