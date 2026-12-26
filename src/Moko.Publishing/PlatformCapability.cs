namespace Moko.Publishing;

/// <summary>平台能力与内容约束的统一声明，供编辑器实时提示、AI 与发布校验共用。</summary>
public sealed record PlatformCapability(
    string Id,
    string DisplayName,
    string ShortName,
    bool IsAuthoring,
    bool SupportsTitle,
    bool TitleRequired,
    int? MaxTitleUtf16Length,
    int? MaxBodyWithTopicsLength,
    int? MaxTopicCount,
    bool UsesWeightedBodyLength,
    int? MaxWeightedBodyLength,
    int MinMediaCount,
    int MaxMediaCount,
    long MaxMediaBytes,
    IReadOnlyList<string> AllowedImageExtensions,
    Func<string, IReadOnlyList<string>, int> MeasureBodyLength)
{
    public bool SupportsSchedule { get; init; }
    public bool SupportsVisibility { get; init; }
    public bool SupportsDeclarations { get; init; }
    public bool SupportsCover { get; init; }
    public bool SupportsLocation { get; init; }
    public bool SupportsMentions { get; init; }
    public bool SupportsCollection { get; init; }
    public IReadOnlyList<string> AllowedVideoExtensions { get; init; } = [];
    public long MaxVideoBytes { get; init; }
    public double MinVideoDurationSeconds { get; init; }
    public double MaxVideoDurationSeconds { get; init; }

    public static PlatformCapability DefaultFor(PlatformDescriptor descriptor) => new(
        descriptor.Id,
        descriptor.DisplayName,
        descriptor.DisplayName,
        false,
        SupportsTitle: true,
        TitleRequired: true,
        MaxTitleUtf16Length: null,
        MaxBodyWithTopicsLength: null,
        MaxTopicCount: null,
        UsesWeightedBodyLength: false,
        MaxWeightedBodyLength: null,
        MinMediaCount: 0,
        MaxMediaCount: 18,
        MaxMediaBytes: 10L * 1024 * 1024,
        [".jpg", ".jpeg", ".png", ".webp"],
        (body, _) => body.Length);
}
