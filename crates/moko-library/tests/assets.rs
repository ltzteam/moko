use moko_library::Library;
use moko_protocol::PlatformId;

#[test]
fn imported_assets_are_local_and_keep_draft_order() {
    let library = Library::in_memory().expect("library");
    let source = library.create_document("Title", "Body").expect("source");
    let draft = library
        .derive_platform_draft(&source.id, PlatformId::from("xiaohongshu"))
        .expect("draft");
    let directory = std::env::temp_dir().join(format!("moko-import-{}", uuid::Uuid::new_v4()));
    std::fs::create_dir_all(&directory).expect("temp directory");
    let first = directory.join("first.png");
    let second = directory.join("second.png");
    std::fs::write(&first, b"first").expect("first image");
    std::fs::write(&second, b"second").expect("second image");

    let first_asset = library
        .import_asset(&draft.id, &first)
        .expect("first import");
    let second_asset = library
        .import_asset(&draft.id, &second)
        .expect("second import");
    let reloaded = library
        .derive_platform_draft(&source.id, PlatformId::from("xiaohongshu"))
        .expect("reload");

    assert_eq!(
        reloaded.asset_ids,
        vec![first_asset.id.clone(), second_asset.id.clone()]
    );
    let resolved = library
        .resolve_asset_paths(&reloaded)
        .expect("resolve paths");
    assert_eq!(
        resolved.asset_ids,
        vec![
            first_asset.path.to_string_lossy().into_owned(),
            second_asset.path.to_string_lossy().into_owned(),
        ]
    );
    assert_ne!(first_asset.path, first);
    assert!(first_asset.path.is_file());
    let _ = std::fs::remove_dir_all(directory);
}
