namespace Moko.Publishing;

public sealed partial class LocalFixtureAdapter : IPlatformSensingProvider, IPlatformSelectorSource
{
    private static readonly Lazy<IReadOnlyList<SelectorQuery>> FixtureSelectors = new(() =>
    [
        new SelectorQuery { Key = "fixture.title", Selector = "[data-moko-key=\"title\"]", Read = ReadRule.Value },
        new SelectorQuery { Key = "fixture.body", Selector = "[data-moko-key=\"body\"]", Read = ReadRule.Auto },
        new SelectorQuery { Key = "fixture.file", Selector = "input[type=\"file\"]", Attributes = ["accept", "disabled"], Read = ReadRule.Value },
        new SelectorQuery { Key = "fixture.publish", Selector = "[data-moko-key=\"publish\"]", Read = ReadRule.Text },
        new SelectorQuery { Key = "fixture.result", Selector = "[data-moko-key=\"result\"]", Read = ReadRule.Text },
    ]);

    public IReadOnlyList<SelectorQuery> Selectors => FixtureSelectors.Value;

    public PlatformSensingProfile SensingProfile { get; } = new()
    {
        PlatformId = "local-fixture",
        DisplayName = "本地基础 fixture",
        IsAuthoring = false,
        IsFixturePlatform = true,
        EntryUrl = "http://localhost:8765/fixtures/local-editor.html",
        FixtureStatus = "local_fixture",
        Hostnames = ["localhost", "127.0.0.1"],
        PathPatterns = [],
        FixtureRoutes =
        [
            new FixtureRouteRule { Hostnames = ["localhost", "127.0.0.1"], PathPrefix = "/fixtures/local-editor.html", ExactPath = true },
        ],
        BlockRules = [],
        PageStates =
        [
            new PageStateRule { Id = "published", Label = "已提交（本地 fixture）", Priority = 90, PageStateFlag = "published" },
            new PageStateRule { Id = "compose_editor", Label = "本地测试编辑器", Priority = 50, UrlIncludes = "/fixtures/local-editor.html" },
            new PageStateRule { Id = "compose_editor", Label = "本地测试编辑器", Priority = 45, RequiredSelectorKeys = ["fixture.title", "fixture.body"] },
        ],
        EditorReadySelectorKeys = ["fixture.title", "fixture.body"],
        Features =
        [
            new PlatformFeatureDefinition
            {
                Id = "compose.post", DisplayName = "本地编辑器填写与提交", Category = "compose",
                Description = "本地测试页标题、正文填写与提交回读，仅用于本机联调。",
                EntryUrl = "http://localhost:8765/fixtures/local-editor.html",
                ApplicablePageStateIds = ["compose_editor"],
                RequiredControlSelectorKeys = ["fixture.title", "fixture.body"],
                OptionalControlSelectorKeys = ["fixture.file"],
                ReadbackSelectorKeys = ["fixture.title", "fixture.body", "fixture.result"],
            },
        ],
        ProtectedCommitSelectorKeys = [],
        ProtectedCommitSelectors = [],
        AccountStorageKeys = [],
    };
}
