namespace Moko.Domain;

public static class PlatformIds
{
    public const string Xiaohongshu = "xiaohongshu";
    public const string Twitter = "twitter";
    public const string LocalFixture = "local-fixture";

    public static bool IsAuthoringPlatform(string platformId) => platformId is Xiaohongshu or Twitter;

    public static int MaxImages(string platformId) => platformId switch
    {
        Xiaohongshu => 18,
        Twitter => 4,
        _ => 0,
    };

    public static string DisplayName(string platformId) => platformId switch
    {
        Xiaohongshu => "小红书图文",
        Twitter => "Twitter",
        LocalFixture => "本地测试",
        _ => platformId,
    };

    public static string ShortName(string platformId) => platformId switch
    {
        Xiaohongshu => "小红书",
        Twitter => "Twitter",
        LocalFixture => "本地测试",
        _ => platformId,
    };
}

public enum ChatRole
{
    User,
    Assistant,
    Tool,
}

public enum MessageStatus
{
    Streaming,
    Complete,
    Failed,
    Stopped,
}

public enum DraftStatus
{
    Draft,
    Publishing,
    NeedsHuman,
    Submitted,
}

public enum DraftChangeKind
{
    Initial,
    Manual,
    Ai,
    Undo,
    Copied,
}

public enum PublishBatchStatus
{
    Pending,
    Queued,
    Running,
    Completed,
    PartiallyCompleted,
    Cancelled,
    Failed,
}

public sealed record PublishBatch(
    Guid Id,
    Guid CreationId,
    PublishBatchStatus Status,
    int TotalCount,
    int SucceededCount,
    DateTimeOffset CreatedAt,
    DateTimeOffset? StartedAt,
    DateTimeOffset? FinishedAt);

public sealed record ExcludedBatchVariant(Guid DraftId, string Reason);

public sealed record PublishBatchResult(
    Guid BatchId,
    PublishBatch Batch,
    IReadOnlyList<PublishConfirmation> Confirmations,
    IReadOnlyList<ExcludedBatchVariant> Excluded);

public enum PublishConfirmationStatus
{
    Pending,
    Cancelled,
    Expired,
    Accepted,
}

public enum PublishRunStatus
{
    Queued,
    Running,
    NeedsHuman,
    Submitted,
    Failed,
    Cancelled,
    RecordFailed,
}

public sealed record CreativeSession(
    Guid Id,
    string Title,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt);

public sealed record CreativeSessionSummary(
    Guid Id,
    string Title,
    DateTimeOffset UpdatedAt,
    Guid? DraftId,
    DraftStatus? DraftStatus,
    string? Preview = null,
    bool IsArchived = false,
    string? PlatformId = null,
    string? AggregateKind = null)
{
    public string Kind => AggregateKind ?? DraftStatus switch
    {
        Domain.DraftStatus.Submitted => "已提交",
        Domain.DraftStatus.Publishing => "发布中",
        Domain.DraftStatus.NeedsHuman => "待核对",
        Domain.DraftStatus.Draft => "草稿",
        _ => "对话",
    };
}

public sealed record ChatMessage(
    Guid Id,
    Guid SessionId,
    long Sequence,
    ChatRole Role,
    string Content,
    string ContentJson,
    MessageStatus Status,
    DateTimeOffset CreatedAt);

public sealed record PlatformDraftOptions(
    bool ScheduleEnabled = false,
    DateTimeOffset? ScheduleTime = null,
    string NoteKind = "image_text",
    string? Visibility = null,
    bool OriginalDeclaration = false,
    bool AiContentDeclaration = false,
    string? RepostSource = null,
    Guid? CoverAssetId = null,
    string? CoverCropRatio = null,
    string? Location = null,
    IReadOnlyList<string>? Mentions = null,
    string? CollectionName = null,
    bool CreateNewCollection = false,
    string? CollectionDescription = null,
    string? TargetAccountId = null,
    bool ClearLocation = false);

public sealed record DraftContent(
    string Title,
    string Body,
    IReadOnlyList<string> Topics,
    IReadOnlyList<Guid> AssetIds,
    PlatformDraftOptions? Options = null)
{
    public static DraftContent Empty { get; } = new("", "", [], []);

    public DraftContent Normalize() => new(
        Title.Trim(),
        Body.Replace("\r\n", "\n", StringComparison.Ordinal).Trim(),
        Topics.Select(topic => topic.Trim().TrimStart('#')).Where(topic => topic.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase).ToArray(),
        AssetIds.Distinct().ToArray(), Options is null ? null : Options with
        {
            ScheduleTime = Options.ScheduleEnabled ? Options.ScheduleTime : null,
            NoteKind = string.IsNullOrWhiteSpace(Options.NoteKind) ? "image_text" : Options.NoteKind,
            Visibility = string.IsNullOrWhiteSpace(Options.Visibility) ? null : Options.Visibility.Trim().ToLowerInvariant(),
            RepostSource = string.IsNullOrWhiteSpace(Options.RepostSource) ? null : Options.RepostSource.Trim(),
            CoverCropRatio = string.IsNullOrWhiteSpace(Options.CoverCropRatio) ? null : Options.CoverCropRatio.Trim(),
            Location = string.IsNullOrWhiteSpace(Options.Location) ? null : Options.Location.Trim(),
            Mentions = Options.Mentions is null ? null : Options.Mentions.Select(m => (m ?? "").Trim().TrimStart('@').Trim()).Where(m => m.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase).ToArray(),
            CollectionName = string.IsNullOrWhiteSpace(Options.CollectionName) ? null : Options.CollectionName.Trim(),
            CollectionDescription = string.IsNullOrWhiteSpace(Options.CollectionDescription) ? null : Options.CollectionDescription.Trim(),
            TargetAccountId = string.IsNullOrWhiteSpace(Options.TargetAccountId) ? null : Options.TargetAccountId.Trim(),
        });
}

public sealed record CreationDraft(
    Guid Id,
    Guid CreationId,
    Guid SessionId,
    string PlatformId,
    long CreationRevision,
    long Revision,
    DraftContent Content,
    DraftStatus Status,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt,
    Guid? DerivedFromDraftId = null,
    DraftContent? DerivedBaseSnapshot = null,
    string? PublishedUrl = null,
    string? PlatformContentId = null,
    DateTimeOffset? PublishedAt = null);

public sealed record DraftRevision(
    Guid Id,
    Guid DraftId,
    long BaseRevision,
    long ResultRevision,
    DraftChangeKind Kind,
    string Summary,
    DraftContent Before,
    DraftContent After,
    DateTimeOffset CreatedAt);

public sealed record LocalAsset(
    Guid Id,
    string Path,
    string OriginalName,
    string MediaType,
    long ByteLength,
    DateTimeOffset CreatedAt);

public sealed record PublishTarget(
    string Fingerprint,
    string DisplayName,
    string? AccountId)
{
    public static PublishTarget Unconfirmed { get; } = new(
        "default-chrome:unconfirmed",
        "当前 Chrome",
        null);

    public bool IsConfirmed => AccountId is not null;
}

public sealed record PublishConfirmation(
    Guid Id,
    Guid DraftId,
    long DraftRevision,
    DraftContent Snapshot,
    PublishTarget Target,
    PublishConfirmationStatus Status,
    DateTimeOffset CreatedAt,
    DateTimeOffset? ResolvedAt,
    Guid? BatchId = null);

public sealed record PublishTask(
    Guid Id,
    Guid DraftId,
    Guid ConfirmationId,
    string PlatformId,
    PublishRunStatus Status,
    string AdapterStateJson,
    string? Message,
    bool CommitAttempted,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt,
    Guid? BatchId = null,
    int BatchOrdinal = 0,
    string? PublishedUrl = null,
    string? PlatformStatus = null);

public sealed record PlatformAccountProfile(
    string AccountId,
    string RedId,
    string DisplayName,
    string? Remark,
    PlatformDraftOptions? DefaultOptions,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt);

public sealed record NoteCommentItem(string CommentId, string Author, string Text, string? LikeText, bool IsAuthor, string? PublishedAt = null);

public sealed record PublicInteractionAudit(
    string Kind,
    string NoteId,
    string? CommentId,
    string? AccountId,
    ulong? TabId,
    string ConfirmationMode,
    string ResultStatus,
    string? BeforeState,
    string? AfterState,
    DateTimeOffset ExecutedAt,
    string? TicketId = null);

public sealed record NoteMetricsSnapshot(
    Guid Id,
    string PlatformId,
    string NoteId,
    string? AccountId,
    Guid? DraftId,
    Guid? CreationId,
    DateTimeOffset CapturedAt,
    double? Impressions,
    double? Views,
    double? Likes,
    double? Collects,
    double? Comments,
    double? Shares,
    double? Follows,
    double? CompletionRate,
    string? Title = null);

public sealed record PublishTaskOverview(
    PublishTask Task,
    Guid SessionId,
    PublishConfirmation Confirmation);

public sealed record PublishTaskDetail(
    PublishTaskOverview Overview,
    IReadOnlyList<LocalAsset> Assets,
    IReadOnlyList<AuditEventRecord> Events,
    string? PublishedUrl = null,
    string? ExternalContentId = null,
    string? PlatformStatus = null);

public sealed record AuditEventRecord(
    long Sequence,
    DateTimeOffset Timestamp,
    string Kind,
    string DetailJson);

public sealed record PublishCompletion(
    Guid TaskId,
    PublishRunStatus Status,
    string AdapterStateJson,
    string? Message,
    bool CommitAttempted,
    IReadOnlyList<AuditEventRecord> Events,
    string? PublishedUrl = null,
    string? ExternalContentId = null,
    string? PlatformStatus = null);
