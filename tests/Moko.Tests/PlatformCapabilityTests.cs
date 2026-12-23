using Moko.Application;
using Moko.Desktop.Services;
using Moko.Domain;
using Moko.Publishing;
using Moko.Publishing.Twitter;
using Moko.Publishing.Xiaohongshu;
using Xunit;

namespace Moko.Tests;

public sealed class PlatformCapabilityTests
{
    [Fact]
    public void Registry_is_single_source_of_adapters_and_capabilities()
    {
        var registry = PlatformCatalog.CreateRegistry();

        Assert.Same(registry, registry);
        Assert.Equal(3, registry.Adapters.Count);
        Assert.Equal(["xiaohongshu", "twitter"], registry.AuthoringCapabilities.Select(c => c.Id).ToArray());
        Assert.Equal("小红书图文", registry.Get("xiaohongshu").Capability.DisplayName);
        Assert.Equal("小红书", registry.Get("xiaohongshu").Capability.ShortName);
        Assert.Throws<InvalidOperationException>(() => registry.Get("unknown"));

        Assert.Throws<ArgumentException>(() => new PlatformRegistry([new XiaohongshuAdapter(), new XiaohongshuAdapter()]));
    }

    [Fact]
    public void Capability_limits_and_measure_match_adapter_validation_boundaries()
    {
        var image = Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".png");
        File.WriteAllBytes(image, Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mNk+M9QDwADhgGAWjR9awAAAABJRU5ErkJggg=="));
        try
        {
            var xhs = new XiaohongshuAdapter();
            var xhsCap = xhs.Capability;
            Assert.True(xhsCap.SupportsTitle && xhsCap.TitleRequired);
            Assert.False(xhsCap.UsesWeightedBodyLength);

            var exactTitle = xhs.Validate(Draft(xhs, new DraftContent(new string('题', xhsCap.MaxTitleUtf16Length!.Value), "正文", [], []), []));
            Assert.DoesNotContain(exactTitle, i => i.Code == "title_too_long");
            var overTitle = xhs.Validate(Draft(xhs, new DraftContent(new string('题', xhsCap.MaxTitleUtf16Length.Value + 1), "正文", [], []), []));
            Assert.Contains(overTitle, i => i.Code == "title_too_long");

            var exactBody = new string('文', xhsCap.MaxBodyWithTopicsLength!.Value - " #tag".Length);
            var exactBodyIssues = xhs.Validate(Draft(xhs, new DraftContent("题", exactBody, ["tag"], []), []));
            Assert.DoesNotContain(exactBodyIssues, i => i.Code == "content_length_invalid");
            Assert.Equal(xhsCap.MaxBodyWithTopicsLength, xhsCap.MeasureBodyLength(exactBody, ["tag"]));
            var overBody = exactBody + "文";
            Assert.Contains(xhs.Validate(Draft(xhs, new DraftContent("题", overBody, ["tag"], []), [])), i => i.Code == "content_length_invalid");

            Assert.DoesNotContain(xhs.Validate(Draft(xhs, new DraftContent("题", "正文", Enumerable.Range(0, xhsCap.MaxTopicCount!.Value).Select(i => $"t{i}").ToArray(), []), [])), i => i.Code == "too_many_topics");
            Assert.Contains(xhs.Validate(Draft(xhs, new DraftContent("题", "正文", Enumerable.Range(0, xhsCap.MaxTopicCount.Value + 1).Select(i => $"t{i}").ToArray(), []), [])), i => i.Code == "too_many_topics");

            Assert.DoesNotContain(xhs.Validate(Draft(xhs, new DraftContent("题", "正文", [], Enumerable.Repeat(Guid.NewGuid(), xhsCap.MaxMediaCount).ToArray()), Enumerable.Repeat(image, xhsCap.MaxMediaCount).ToArray())), i => i.Code == "image_count_invalid");
            Assert.Contains(xhs.Validate(Draft(xhs, new DraftContent("题", "正文", [], Enumerable.Repeat(Guid.NewGuid(), xhsCap.MaxMediaCount + 1).ToArray()), Enumerable.Repeat(image, xhsCap.MaxMediaCount + 1).ToArray())), i => i.Code == "image_count_invalid");

            var tw = new TwitterAdapter();
            var twCap = tw.Capability;
            Assert.False(twCap.SupportsTitle);
            Assert.True(twCap.UsesWeightedBodyLength);
            Assert.DoesNotContain(tw.Validate(Draft(tw, new DraftContent("", new string('汉', 140), [], []), [])), i => i.Code == "content_too_long");
            Assert.Contains(tw.Validate(Draft(tw, new DraftContent("", new string('汉', 141), [], []), [])), i => i.Code == "content_too_long");
            Assert.Equal(280, twCap.MeasureBodyLength(new string('汉', 140), []));
        }
        finally
        {
            File.Delete(image);
        }
    }

    [Fact]
    public void DraftValidator_matches_adapter_validate_for_platform_content_and_asset_paths()
    {
        var registry = PlatformCatalog.CreateRegistry();
        var validator = new DraftValidator(registry.Adapters);
        var image = Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".png");
        File.WriteAllBytes(image, new byte[32]);
        try
        {
            var cases = new[]
            {
                ("xiaohongshu", new DraftContent("", new string('长', 1005), ["a", "A"], [Guid.NewGuid()]), new[] { "bad-ext.gif" }),
                ("xiaohongshu", new DraftContent("正常标题", "正常正文", ["咖啡"], []), Array.Empty<string>()),
                ("twitter", new DraftContent("", new string('汉', 150), ["AI", "ai"], []), Array.Empty<string>()),
            };
            foreach (var (platformId, content, paths) in cases)
            {
                var issues = validator.Validate(platformId, content, paths);
                var direct = registry.Get(platformId).Validate(new PublishDraft("d", platformId, 1, 1, content.Title, content.Body, paths, content.Topics, []));
                Assert.Equal(direct.Select(i => (i.Code, i.Message, i.Field)), issues.Select(i => (i.Code, i.Message, i.Field)));
            }
        }
        finally
        {
            File.Delete(image);
        }
    }

    private static PublishDraft Draft(IPlatformAdapter adapter, DraftContent content, IReadOnlyList<string> paths) =>
        new("d", adapter.Descriptor.Id, 1, 1, content.Title, content.Body, paths, content.Topics, []);

    [Fact]
    public void PublishNodeViewModel_validates_through_the_injected_registry()
    {
        using var fixture = new TestStore();
        var session = fixture.Store.CreateSession("测试");
        var draft = fixture.Creations.Create(session.Id, TestData.Content());
        var publish = new PublishService(fixture.Store, new NoopRunner());
        var confirmation = publish.Prepare(draft.Id, draft.Revision);
        var customAdapter = new CustomIssueAdapter();
        var registry = new PlatformRegistry([customAdapter]);

        var vm = new Moko.Desktop.ViewModels.PublishNodeViewModel(publish, fixture.Store, draft, confirmation, registry);

        Assert.Equal(["来自注入注册表的校验错误"], vm.Issues);
    }

    private sealed class CustomIssueAdapter : IPlatformAdapter
    {
        public PlatformDescriptor Descriptor { get; } = new("xiaohongshu", "小红书图文", "test", 1, []);
        public IReadOnlyList<ValidationIssue> Validate(PublishDraft draft) => [new ValidationIssue("custom", "来自注入注册表的校验错误", "body")];
        public AdapterState InitialState(PublishDraft draft) => AdapterState.Create("init");
        public AdapterDecision Next(AdapterState state, Observation observation) => AdapterDecision.NeedsHuman(state, "noop");
    }

    private sealed class NoopRunner : IPublishTaskRunner
    {
        public Task<PublishTaskResult> ExecuteAsync(PublishTask task, CancellationToken cancellationToken) => throw new NotSupportedException();
    }
}
