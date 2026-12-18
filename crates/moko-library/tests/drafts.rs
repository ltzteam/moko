use moko_library::Library;
use moko_protocol::PlatformId;

#[test]
fn source_changes_never_silently_overwrite_platform_edits() {
    let library = Library::in_memory().expect("library");
    let source = library
        .create_document("原始标题", "原始正文")
        .expect("source");
    let mut draft = library
        .derive_platform_draft(&source.id, PlatformId::from("twitter"))
        .expect("draft");
    draft.body = "Twitter 独立正文".into();
    library
        .update_platform_draft(&draft)
        .expect("save platform edit");
    library
        .update_document(&source.id, "新标题", "主稿新正文")
        .expect("source update");

    let preserved = library
        .derive_platform_draft(&source.id, PlatformId::from("twitter"))
        .expect("derive again");
    assert_eq!(preserved.body, "Twitter 独立正文");
    assert_eq!(preserved.source_revision, 1);
    assert_eq!(preserved.revision, 2);

    let regenerated = library
        .regenerate_platform_draft(&source.id, PlatformId::from("twitter"))
        .expect("explicit regenerate");
    assert_eq!(regenerated.body, "主稿新正文");
    assert_eq!(regenerated.source_revision, 2);
    assert_eq!(regenerated.revision, 3);
}
