namespace Moko.Domain;

public interface IMokoStore
{
    IReadOnlyList<CreativeSessionSummary> ListSessions();
    IReadOnlyList<CreativeSessionSummary> ListArchivedSessions();
    void RenameSession(Guid sessionId, string title);
    void SetSessionArchived(Guid sessionId, bool archived);
    void DeleteSession(Guid sessionId);
    CreativeSession? GetSession(Guid sessionId);
    CreativeSession CreateSession(string title);
    ChatMessage AppendMessage(Guid sessionId, ChatRole role, string content, string contentJson, MessageStatus status);
    IReadOnlyList<ChatMessage> ListMessages(Guid sessionId);
    ChatMessage UpdateMessage(Guid messageId, string content, string contentJson, MessageStatus status);

    CreationDraft? GetDraft(Guid draftId);
    CreationDraft? GetDraftBySession(Guid sessionId);
    CreationDraft CreateDraft(Guid sessionId, DraftContent content, string platformId = PlatformIds.Xiaohongshu);
    CreationDraft UpdateDraft(Guid draftId, long expectedRevision, DraftContent content, DraftChangeKind kind, string summary, bool trackHistory);
    DraftRevision? GetLatestTrackedRevision(Guid draftId);
    CreationDraft CopyDraft(Guid draftId);
    CreationDraft DeriveDraft(Guid draftId, string targetPlatformId);
    IReadOnlyList<CreationDraft> ListDraftsByCreation(Guid creationId);
    IReadOnlyList<CreationDraft> ListDraftsBySession(Guid sessionId);
    Guid? GetActiveCreationId(Guid sessionId);
    Guid? GetPrimaryDraftId(Guid creationId);
    CreationDraft CreateVariant(Guid creationId, DraftContent content, string platformId, Guid? derivedFromDraftId = null, DraftContent? derivedBaseSnapshot = null);
    CreationDraft ApplyVariantSync(Guid draftId, Guid sourceDraftId, long expectedTargetRevision, DraftContent content, DraftChangeKind kind, string summary, bool trackHistory);
    void SetDraftStatus(Guid draftId, DraftStatus status);

    LocalAsset RegisterAsset(string path, string originalName, string mediaType, long byteLength);
    IReadOnlyList<LocalAsset> GetAssets(IEnumerable<Guid> assetIds);

    PublishConfirmation PreparePublish(Guid draftId, long expectedRevision);
    PublishConfirmation? GetPublishConfirmation(Guid confirmationId);
    PublishConfirmation BindPublishTarget(Guid confirmationId, PublishTarget target);
    PublishConfirmation CancelPublish(Guid confirmationId);
    PublishTask ConfirmPublish(Guid confirmationId, long expectedRevision, string expectedTargetFingerprint);
    IReadOnlyList<PublishTask> ListPublishTasks(int limit);
    IReadOnlyList<PublishTaskOverview> ListPublishTaskOverviews(int limit);
    PublishTaskDetail? GetPublishTaskDetail(Guid taskId);
    void RecoverInterruptedPublishTasks();
    void CompletePublish(PublishCompletion completion);
    void SaveActionTicket(string token, string kind, string payloadJson, DateTimeOffset expiresAt);
    string? TryConsumeActionTicket(string token, string kind, DateTimeOffset now);
    string? PeekActionTicket(string token, string kind, DateTimeOffset now) => null;
    void SavePublicInteractionAudit(PublicInteractionAudit audit) { }
    int CountPublicInteractionsSince(string kind, string resultStatus, DateTimeOffset since) => 0;
    IReadOnlyList<PublicInteractionAudit> ListRecentPublicInteractionAudits(int limit = 50) => [];
    void SaveAccountProfile(PlatformAccountProfile profile);
    PlatformAccountProfile? GetAccountProfile(string platformId, string accountId);
    IReadOnlyList<PlatformAccountProfile> ListAccountProfiles(string platformId);
    void DeleteAccountProfile(string platformId, string accountId);
    void SaveNoteCommentSnapshot(string platformId, string noteId, string? accountId, DateTimeOffset capturedAt, IReadOnlyList<NoteCommentItem> comments);
    IReadOnlyList<NoteCommentItem> GetLatestNoteComments(string platformId, string noteId);
    void SavePublicNoteSnapshot(string platformId, string noteId, string? accountId, DateTimeOffset capturedAt, string payloadJson) { }
    string? GetLatestPublicNoteSnapshot(string platformId, string noteId) => null;
    void SavePublicNoteCommentSnapshot(string platformId, string noteId, string? accountId, DateTimeOffset capturedAt, string payloadJson) { }
    string? GetLatestPublicNoteCommentSnapshot(string platformId, string noteId) => null;
    void SaveNoteMetricsSnapshots(IReadOnlyList<NoteMetricsSnapshot> snapshots);
    IReadOnlyList<NoteMetricsSnapshot> ListNoteMetricsSnapshots(string platformId, Guid? draftId = null, Guid? creationId = null, string? accountId = null, DateTimeOffset? since = null, int limit = 100);
    PublishTask? GetPublishTask(Guid taskId);
    void UpdateRunningPublishTask(Guid taskId, string? adapterStateJson, string? message, bool commitAttempted, IReadOnlyList<AuditEventRecord> events);
    PublishBatchResult PrepareBatch(Guid creationId, IReadOnlyList<Guid> draftIds);
    PublishBatch? GetPublishBatch(Guid batchId);
    void SavePublishBatch(PublishBatch batch);
    IReadOnlyList<PublishConfirmation> ListPublishConfirmationsByBatch(Guid batchId);
    IReadOnlyList<PublishTask> ListPublishTasksByBatch(Guid batchId);
    PublishTask? GetLatestPublishTaskForDraft(Guid draftId);
    IReadOnlyList<PublishTask> CancelUnstartedBatchTasks(Guid batchId, IReadOnlyList<Guid> taskIds);
    IReadOnlyList<PublishTask> ConfirmBatchPublish(Guid batchId, IReadOnlyList<Guid> confirmationIds);
}

public sealed class RevisionConflictException(long actualRevision) : InvalidOperationException("草稿已被修改，请基于最新内容重试。")
{
    public long ActualRevision { get; } = actualRevision;
}

public sealed class DraftLockedException() : InvalidOperationException("当前版本正在发布、需要核对或已经提交，不能直接修改。");

public sealed class PublishConfirmationException(string message) : InvalidOperationException(message);
