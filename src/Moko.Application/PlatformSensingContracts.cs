using System.Text.Json.Nodes;

namespace Moko.Application;

public interface IPlatformSensingService
{
    Task<BrowserContextResult> GetContextAsync(BrowserContextRequest request, CancellationToken cancellationToken = default);
    Task<PlatformFeaturesResult> ListPlatformFeaturesAsync(PlatformFeaturesRequest request, CancellationToken cancellationToken = default);
    Task<PlatformInspectionResult> InspectPlatformAsync(InspectPlatformRequest request, CancellationToken cancellationToken = default);
    Task<SelectorHealthReport> VerifySelectorsAsync(VerifySelectorsRequest request, CancellationToken cancellationToken = default);
    Task<DiagnosticActionResult> RunDiagnosticActionAsync(DiagnosticActionRequest request, CancellationToken cancellationToken = default);
    Task<NoteCommentsResult> ReadNoteCommentsAsync(NoteCommentsRequest request, CancellationToken cancellationToken = default) =>
        Task.FromResult(new NoteCommentsResult { Ok = false, PlatformId = request.Platform, Error = new SensingErrorInfo { Code = "unsupported_platform", Message = "当前感知服务未实现评论只读读取" } });
    Task<NoteMetricsReadResult> ReadNoteMetricsAsync(NoteMetricsRequest request, CancellationToken cancellationToken = default) =>
        Task.FromResult(new NoteMetricsReadResult { Ok = false, PlatformId = request.Platform, Error = new SensingErrorInfo { Code = "unsupported_platform", Message = "当前感知服务未实现笔记数据只读采集" } });
    Task<ManagedNotesResult> ReadManagedNotesAsync(ManagedNotesRequest request, CancellationToken cancellationToken = default) =>
        Task.FromResult(new ManagedNotesResult { Ok = false, PlatformId = request.Platform, Error = new SensingErrorInfo { Code = "unsupported_platform", Message = "当前感知服务未实现笔记管理只读列表读取" } });
    Task<TopicInsightsResult> ReadTopicInsightsAsync(TopicInsightsRequest request, CancellationToken cancellationToken = default) =>
        Task.FromResult(new TopicInsightsResult { Ok = false, PlatformId = request.Platform, Error = new SensingErrorInfo { Code = "unsupported_platform", Message = "当前感知服务未实现话题/灵感只读读取" } });
    Task<PublicNoteResult> ReadPublicNoteAsync(PublicNoteRequest request, CancellationToken cancellationToken = default) =>
        Task.FromResult(new PublicNoteResult { Ok = false, PlatformId = request.Platform, Error = new SensingErrorInfo { Code = "unsupported_platform", Message = "当前感知服务未实现公域笔记详情只读" } });
    Task<PublicNoteCommentsResult> ReadPublicNoteCommentsAsync(PublicNoteCommentsRequest request, CancellationToken cancellationToken = default) =>
        Task.FromResult(new PublicNoteCommentsResult { Ok = false, PlatformId = request.Platform, Error = new SensingErrorInfo { Code = "unsupported_platform", Message = "当前感知服务未实现公域评论只读" } });
}

public sealed record PublicNoteCommentsRequest
{
    public string Platform { get; init; } = "xiaohongshu";
    public ulong? TabId { get; init; }
    public int Limit { get; init; } = 30;
}

public sealed record PublicNoteCommentItem
{
    public string CommentId { get; init; } = "";
    public string? ParentCommentId { get; init; }
    public string Author { get; init; } = "";
    public bool IsAuthor { get; init; }
    public string Body { get; init; } = "";
    public string? LikeText { get; init; }
    public string? LikeCountText { get; init; }
    public long? LikeCount { get; init; }
    public string? TimeLocationText { get; init; }
    public List<PublicNoteCommentItem> Replies { get; init; } = [];
}

public sealed record PublicNoteCommentsResult
{
    public bool Ok { get; init; } = true;
    public string PlatformId { get; init; } = "";
    public ulong? TabId { get; init; }
    public string PageStateId { get; init; } = "";
    public string? AccountId { get; init; }
    public string? NoteId { get; init; }
    public IReadOnlyList<PublicNoteCommentItem> Comments { get; init; } = [];
    public int LoadedCommentCount { get; init; }
    public int TotalReturnedComments { get; init; }
    public bool HasMoreExpandableReplies { get; init; }
    public bool PartialParse { get; init; }
    public int UnattachedRepliesCount { get; init; }
    public SensingErrorInfo? Error { get; init; }
}

public sealed record PublicNoteRequest
{
    public string Platform { get; init; } = "xiaohongshu";
    public ulong? TabId { get; init; }
}

public sealed record PublicNoteDetail
{
    public string? NoteId { get; init; }
    /// <summary>不含 xsec_token 会话参数的规范链接。</summary>
    public string? Url { get; init; }
    public string Title { get; init; } = "";
    public string Body { get; init; } = "";
    public bool BodyTruncated { get; init; }
    public IReadOnlyList<string> Tags { get; init; } = [];
    public string AuthorName { get; init; } = "";
    public string? PublishedOrEditedText { get; init; }
    public string? LikeCountText { get; init; }
    public long? LikeCount { get; init; }
    public string? CollectCountText { get; init; }
    public long? CollectCount { get; init; }
    public string? CommentCountText { get; init; }
    public long? CommentCount { get; init; }
    public bool? IsLiked { get; init; }
    public bool? IsCollected { get; init; }
    public string MediaKind { get; init; } = "unknown";
    public string? AccountId { get; init; }
}

public sealed record PublicNoteResult
{
    public bool Ok { get; init; } = true;
    public string PlatformId { get; init; } = "";
    public ulong? TabId { get; init; }
    public string PageStateId { get; init; } = "";
    public PublicNoteDetail? Detail { get; init; }
    public SensingErrorInfo? Error { get; init; }
}

public sealed record NoteCommentsRequest
{
    public string Platform { get; init; } = "xiaohongshu";
    public ulong? TabId { get; init; }
}

public sealed record NoteCommentsResult
{
    public bool Ok { get; init; } = true;
    public string PlatformId { get; init; } = "";
    public ulong? TabId { get; init; }
    public string? AccountId { get; init; }
    public IReadOnlyList<Moko.Domain.NoteCommentItem> Items { get; init; } = [];
    public SensingErrorInfo? Error { get; init; }
}

public sealed record NoteMetricsRequest
{
    public string Platform { get; init; } = "xiaohongshu";
    public ulong? TabId { get; init; }
}

public sealed record NoteMetricItem
{
    public string NoteId { get; init; } = "";
    public double? Impressions { get; init; }
    public double? Views { get; init; }
    public double? Likes { get; init; }
    public double? Collects { get; init; }
    public double? Comments { get; init; }
    public double? Shares { get; init; }
    public double? Follows { get; init; }
    public double? CompletionRate { get; init; }
    public string? Title { get; init; }
}

public sealed record NoteMetricsReadResult
{
    public bool Ok { get; init; } = true;
    public string PlatformId { get; init; } = "";
    public ulong? TabId { get; init; }
    public string? AccountId { get; init; }
    public IReadOnlyList<NoteMetricItem> Items { get; init; } = [];
    public SensingErrorInfo? Error { get; init; }
}

public sealed record ManagedNotesRequest
{
    public string Platform { get; init; } = "xiaohongshu";
    public ulong? TabId { get; init; }
    public string StatusFilter { get; init; } = "all";
}

public sealed record ManagedNoteItem
{
    public string? NoteId { get; init; }
    public string? Url { get; init; }
    public string Title { get; init; } = "";
    public string StatusCode { get; init; } = "";
    public string StatusLabel { get; init; } = "";
    public string? RejectReason { get; init; }
    public string? ScheduleTime { get; init; }
}

public sealed record ManagedNotesResult
{
    public bool Ok { get; init; } = true;
    public string PlatformId { get; init; } = "";
    public ulong? TabId { get; init; }
    public string PageStateId { get; init; } = "";
    public IReadOnlyList<ManagedNoteItem> Items { get; init; } = [];
    public SensingErrorInfo? Error { get; init; }
}

public sealed record TopicInsightsRequest
{
    public string Platform { get; init; } = "xiaohongshu";
    public ulong? TabId { get; init; }
}

public sealed record TopicInsightItem
{
    public string Name { get; init; } = "";
    public double? HeatValue { get; init; }
    public string? RawHeatText { get; init; }
    public bool IsNewTopic { get; init; }
}

public sealed record TopicInsightsResult
{
    public bool Ok { get; init; } = true;
    public string PlatformId { get; init; } = "";
    public ulong? TabId { get; init; }
    public string PageStateId { get; init; } = "";
    public IReadOnlyList<TopicInsightItem> Items { get; init; } = [];
    public SensingErrorInfo? Error { get; init; }
}

public sealed record SensingErrorInfo
{
    public string Code { get; init; } = "";
    public string Message { get; init; } = "";
    public bool Retryable { get; init; }
    public JsonObject? Details { get; init; }
}

public sealed record BrowserContextRequest
{
    public ulong? TabId { get; init; }
}

public sealed record PlatformFeaturesRequest
{
    public string? PlatformId { get; init; }
}

public sealed record InspectPlatformRequest
{
    public ulong? TabId { get; init; }
    public string? ExpectedPlatformId { get; init; }
    public IReadOnlyList<string>? FeatureIds { get; init; }
    public bool CheckSelectors { get; init; } = true;
    public bool IncludeAxSummary { get; init; }
    public bool Fresh { get; init; }
}

public sealed record VerifySelectorsRequest
{
    public ulong? TabId { get; init; }
    public string PlatformId { get; init; } = "";
    public bool Fresh { get; init; }
}

public sealed record DiagnosticActionRequest
{
    public string Primitive { get; init; } = "";
    public string Mode { get; init; } = "standard";
    public ulong? TabId { get; init; }
    public string ParamsJson { get; init; } = "{}";
    public bool Confirmed { get; init; }
    public bool AllowDeveloperScript { get; init; }
    public string? ConfirmationToken { get; init; }
}

public sealed record DiagnosticActionResult
{
    public bool Ok { get; init; }
    public string Primitive { get; init; } = "";
    public string Mode { get; init; } = "";
    public ulong? TabId { get; init; }
    public JsonObject? Result { get; init; }
    public SensingErrorInfo? Error { get; init; }
    public long DurationMs { get; init; }
    public JsonObject? PostActionSummary { get; init; }
    public bool ScriptExecutedOnLiveOrigin { get; init; }
}

public sealed record ExtensionContextInfo
{
    public bool Connected { get; init; }
    public string? Version { get; init; }
    public uint? ProtocolVersion { get; init; }
    public IReadOnlyList<string>? SupportedPrimitives { get; init; }
    public bool? CdpAvailable { get; init; }
}

public sealed record BrowserTabSummary
{
    public ulong TabId { get; init; }
    public string Url { get; init; } = "";
    public string Origin { get; init; } = "";
    public string Title { get; init; } = "";
    public string Environment { get; init; } = "unknown";
    public bool Restricted { get; init; }
    public string Status { get; init; } = "";
}

public sealed record BrowserTabCandidate
{
    public ulong TabId { get; init; }
    public string Title { get; init; } = "";
    public string Origin { get; init; } = "";
    public bool IsActive { get; init; }
}

public sealed record PlatformMatchInfo
{
    public string? PlatformId { get; init; }
    public string? DisplayName { get; init; }
    public string MatchConfidence { get; init; } = "none";
    public IReadOnlyList<string> MatchReasons { get; init; } = [];
    public IReadOnlyList<string>? CandidatePlatformIds { get; init; }
    public bool PlatformMismatch { get; init; }
    public string? ExpectedPlatformId { get; init; }
}

public sealed record BlockerInfo
{
    public string Code { get; init; } = "";
    public string Message { get; init; } = "";
    public string? EvidenceSummary { get; init; }
}

public sealed record PageStateInfo
{
    public string Id { get; init; } = "unknown";
    public string Label { get; init; } = "未知";
    public IReadOnlyList<string> Flags { get; init; } = [];
    public bool IsEditorReady { get; init; }
    public IReadOnlyList<BlockerInfo> Blockers { get; init; } = [];
}

public sealed record AccountInfo
{
    public string AccountId { get; init; } = "";
    public string DisplayName { get; init; } = "";
}

public sealed record FeatureSummaryEntry
{
    public string Id { get; init; } = "";
    public string Availability { get; init; } = "";
    public string ReasonCode { get; init; } = "";
}

public sealed record FeaturesSummaryInfo
{
    public int DeclaredCount { get; init; }
    public int ReadyCount { get; init; }
    public int BlockedCount { get; init; }
    public int UnknownCount { get; init; }
    public IReadOnlyList<FeatureSummaryEntry> Features { get; init; } = [];
}

public sealed record BrowserContextResult
{
    public bool Ok { get; init; }
    public SensingErrorInfo? Error { get; init; }
    public ExtensionContextInfo Extension { get; init; } = new();
    public bool DiagnosticCdpEnabled { get; init; }
    public BrowserTabSummary? Tab { get; init; }
    public IReadOnlyList<BrowserTabCandidate>? TabCandidates { get; init; }
    public PlatformMatchInfo Platform { get; init; } = new();
    public PageStateInfo PageState { get; init; } = new();
    public AccountInfo? Account { get; init; }
    public string AccountReadStatus { get; init; } = "unknown";
    public FeaturesSummaryInfo? FeaturesSummary { get; init; }
    public IReadOnlyList<string> TransportNotes { get; init; } = [];
    public string DataTrust { get; init; } = "untrusted_web_content";
}

public sealed record PlatformCapabilityInfo
{
    public bool SupportsTitle { get; init; }
    public bool TitleRequired { get; init; }
    public int? MaxTitleUtf16Length { get; init; }
    public int? MaxBodyWithTopicsLength { get; init; }
    public int? MaxTopicCount { get; init; }
    public bool UsesWeightedBodyLength { get; init; }
    public int? MaxWeightedBodyLength { get; init; }
    public int MinMediaCount { get; init; }
    public int MaxMediaCount { get; init; }
    public long MaxMediaBytes { get; init; }
    public IReadOnlyList<string> AllowedImageExtensions { get; init; } = [];
}

public sealed record FeatureCatalogItem
{
    public string Id { get; init; } = "";
    public string Name { get; init; } = "";
    public string Category { get; init; } = "";
    public string Description { get; init; } = "";
    public string? EntryUrl { get; init; }
    public string? ContentConstraints { get; init; }
}

public sealed record PlatformFeatureCatalog
{
    public string PlatformId { get; init; } = "";
    public string DisplayName { get; init; } = "";
    public bool IsAuthoring { get; init; }
    public bool IsFixture { get; init; }
    public string? EntryUrl { get; init; }
    public PlatformCapabilityInfo Capabilities { get; init; } = new();
    public IReadOnlyList<FeatureCatalogItem> Features { get; init; } = [];
}

public sealed record PlatformFeaturesResult
{
    public bool Ok { get; init; }
    public IReadOnlyList<PlatformFeatureCatalog> Platforms { get; init; } = [];
    public SensingErrorInfo? Error { get; init; }
}

public sealed record ControlSummary
{
    public string Key { get; init; } = "";
    public string RoleHint { get; init; } = "";
    public string Group { get; init; } = "required";
    public int MatchCount { get; init; }
    public int VisibleCount { get; init; }
    public int EnabledCount { get; init; }
    public bool UniqueVisible { get; init; }
    public bool RequiresScroll { get; init; }
    public string Summary { get; init; } = "";
}

public sealed record SubmitControlSummary
{
    public string Key { get; init; } = "";
    public int MatchCount { get; init; }
    public int EnabledCount { get; init; }
    public bool? Enabled { get; init; }
}

public sealed record FeatureEvidenceInfo
{
    public string ObservationSource { get; init; } = "content_script";
    public DateTimeOffset CapturedAt { get; init; }
    public string FixtureStatus { get; init; } = "";
    public string NetworkEvidence { get; init; } = "not_captured";
}

public sealed record FeatureProbe
{
    public string FeatureId { get; init; } = "";
    public string DisplayName { get; init; } = "";
    public string Category { get; init; } = "";
    public string Description { get; init; } = "";
    public bool Declared { get; init; }
    public string Applicability { get; init; } = "unknown";
    public string? EntryUrl { get; init; }
    public string Availability { get; init; } = "unknown";
    public string ReasonCode { get; init; } = "";
    public string Reason { get; init; } = "";
    public string Presence { get; init; } = "not_checked";
    public IReadOnlyList<ControlSummary> Controls { get; init; } = [];
    public IReadOnlyDictionary<string, string> Readback { get; init; } = new Dictionary<string, string>();
    public IReadOnlyList<string> ReadbackTruncatedKeys { get; init; } = [];
    public IReadOnlyList<SubmitControlSummary> SubmitControls { get; init; } = [];
    public FeatureEvidenceInfo Evidence { get; init; } = new();
}

public sealed record PageObservationItem
{
    public string Key { get; init; } = "";
    public string? Text { get; init; }
}

public sealed record PageObservationInfo
{
    public string Url { get; init; } = "";
    public string Title { get; init; } = "";
    public string Body { get; init; } = "";
    public bool BodyTruncated { get; init; }
    public string DialogText { get; init; } = "";
    public string AlertText { get; init; } = "";
    public IReadOnlyList<PageObservationItem> Items { get; init; } = [];
}

public sealed record PlatformInspectionResult
{
    public bool Ok { get; init; }
    public SensingErrorInfo? Error { get; init; }
    public BrowserTabSummary? Tab { get; init; }
    public PlatformMatchInfo Platform { get; init; } = new();
    public PageStateInfo PageState { get; init; } = new();
    public AccountInfo? Account { get; init; }
    public string AccountReadStatus { get; init; } = "unknown";
    public IReadOnlyList<FeatureProbe> Features { get; init; } = [];
    public PageObservationInfo? PageObservation { get; init; }
    public string? AxSummary { get; init; }
    public DateTimeOffset CapturedAt { get; init; }
    public long DurationMs { get; init; }
    public string DataTrust { get; init; } = "untrusted_web_content";
}

public sealed record SelectorHealthItem
{
    public string Key { get; init; } = "";
    public string Applicability { get; init; } = "applicable";
    public string Severity { get; init; } = "required";
    public string Status { get; init; } = "ok";
    public int MatchCount { get; init; }
    public int VisibleCount { get; init; }
    public int EnabledCount { get; init; }
    public bool UniqueVisible { get; init; }
    public bool RequiresScroll { get; init; }
    public string? SampleRole { get; init; }
    public string? SampleText { get; init; }
}

public sealed record SelectorSummaryCounts
{
    public int Total { get; init; }
    public int Ok { get; init; }
    public int Missing { get; init; }
    public int HiddenOnly { get; init; }
    public int Ambiguous { get; init; }
    public int NotApplicable { get; init; }
    public int FailedRequired { get; init; }
}

public sealed record SelectorHealthReport
{
    public bool Ok { get; init; }
    public string Platform { get; init; } = "";
    public string Environment { get; init; } = "unknown";
    public string Origin { get; init; } = "";
    public string UrlPath { get; init; } = "";
    public PageStateInfo PageState { get; init; } = new();
    public string Status { get; init; } = "unverifiable";
    public IReadOnlyList<SelectorHealthItem> Selectors { get; init; } = [];
    public SelectorSummaryCounts SummaryCounts { get; init; } = new();
    public string FixtureStatus { get; init; } = "";
    public SensingErrorInfo? Error { get; init; }
    public long DurationMs { get; init; }
    public string DataTrust { get; init; } = "untrusted_web_content";
}
