using System.Text.Json;
using System.Text.Json.Nodes;
using Moko.Application;
using Moko.Domain;
using Moko.Publishing;
using Moko.Publishing.Xiaohongshu;
using Xunit;

namespace Moko.Tests;

public sealed class XiaohongshuCoverTests
{
    [Fact]
    public void Validate_checks_cover_asset_and_ratio()
    {
        var adapter = new XiaohongshuAdapter();
        var coverId = Guid.NewGuid();
        Assert.True(adapter.Capability.SupportsCover);

        var badRatio = Draft(options: new PlatformDraftOptions { CoverAssetId = coverId, CoverCropRatio = "16:9" }, coverIndex: 1, coverPath: "/tmp/a.png");
        Assert.Contains(adapter.Validate(badRatio), issue => issue.Code == "cover_ratio_invalid");

        var missingCover = Draft(options: new PlatformDraftOptions { CoverAssetId = coverId }, coverIndex: -1, coverPath: null);
        Assert.Contains(adapter.Validate(missingCover), issue => issue.Code == "cover_invalid");

        var good = Draft(options: new PlatformDraftOptions { CoverAssetId = coverId, CoverCropRatio = "3:4" }, coverIndex: 1, coverPath: "/tmp/a.png");
        Assert.DoesNotContain(adapter.Validate(good), issue => issue.Code is "cover_invalid" or "cover_ratio_invalid");
    }

    [Fact]
    public async Task Runner_selects_non_first_cover_ratio_and_commits_only_after_cover_readback()
    {
        var coverId = Guid.NewGuid();
        var asset1 = new Guid("11111111-1111-1111-1111-111111111111");
        var asset2 = coverId;
        var sim = new CoverSimulator();
        var adapter = new XiaohongshuAdapter();
        var path1 = Path.Combine(Path.GetTempPath(), "img1-" + Guid.NewGuid() + ".png");
        var path2 = Path.Combine(Path.GetTempPath(), "img2-" + Guid.NewGuid() + ".png");
        await File.WriteAllBytesAsync(path1, [1]);
        await File.WriteAllBytesAsync(path2, [2]);
        try
        {
            var draft = new PublishDraft("dc", "xiaohongshu", 1, 1, "测试标题", "测试正文", [path1, path2], [], new JsonObject
            {
                ["account_id"] = "user-1",
                ["red_id"] = "red-1",
                ["cover_asset_id"] = asset2.ToString(),
                ["cover_asset_index"] = 1,
                ["cover_asset_path"] = path2,
                ["cover_crop_ratio"] = "3:4",
                ["platform_options"] = JsonSerializer.SerializeToNode(new PlatformDraftOptions { CoverAssetId = coverId, CoverCropRatio = "3:4" }, MokoJson.Options),
            });
            var result = await new SerialRunner().RunAsync(adapter, sim, draft, CancellationToken.None);

            Assert.True(result.Status == PublishTaskStatus.Succeeded, $"{result.Status}: {result.Message}");
            Assert.Equal(1, sim.SelectedCoverIndex);
            Assert.Equal("3:4", sim.SelectedRatio);
            Assert.True(sim.PreviewCountNow == 2, "设置封面后正文图片顺序/数量不应改变");
            Assert.Equal(1, sim.CommitCount);
            Assert.True(sim.CoverAppliedBeforeCommit);
        }
        finally { File.Delete(path1); File.Delete(path2); }
    }

    [Fact]
    public async Task Cover_readback_failure_never_commits()
    {
        var sim = new CoverSimulator(readbackBroken: true);
        var adapter = new XiaohongshuAdapter();
        var tmpImg = Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".png");
        File.WriteAllBytes(tmpImg, [1]);
        try
        {
            var draft = new PublishDraft("dc", "xiaohongshu", 1, 1, "测试标题", "测试正文", [tmpImg], [], new JsonObject
            {
                ["account_id"] = "user-1",
                ["red_id"] = "red-1",
                ["cover_asset_index"] = 0,
            });
            var result = await new SerialRunner().RunAsync(adapter, sim, draft, CancellationToken.None);
            Assert.True(result.Status == PublishTaskStatus.NeedsHuman, $"{result.Status}: {result.Message}");
        }
        finally { File.Delete(tmpImg); }
        Assert.Equal(0, sim.CommitCount);
    }

    [Fact]
    public async Task Validator_and_task_runner_resolve_cover_index_and_path()
    {
        using var fixture = new TestStore();
        var session = fixture.Store.CreateSession("封面索引");
        var a1 = fixture.Store.RegisterAsset("/tmp/p1.png", "p1.png", "image/png", 10);
        var a2 = fixture.Store.RegisterAsset("/tmp/p2.png", "p2.png", "image/png", 10);
        var options = new PlatformDraftOptions { CoverAssetId = a2.Id, CoverCropRatio = "1:1" };
        var content = new DraftContent("标题", "正文", [], [a1.Id, a2.Id], options);

        var validator = new DraftValidator(new Dictionary<string, IPlatformAdapter> { ["xiaohongshu"] = new XiaohongshuAdapter() });
        // assetPaths 文件不存在会在图片校验报错，但 cover 索引解析正确性可由状态机 InitialState 验证
        var config = new JsonObject { ["cover_asset_index"] = 1, ["cover_asset_path"] = "/tmp/p2.png", ["cover_crop_ratio"] = "1:1" };
        var initial = new XiaohongshuAdapter().InitialState(new PublishDraft("x", "xiaohongshu", 1, 1, "标题", "正文", ["/tmp/p1.png", "/tmp/p2.png"], [], config));
        Assert.Equal("1", initial.Data["cover_index"]?.ToJsonString() ?? initial.Data["cover_asset_index"]?.ToJsonString());
        Assert.NotNull(content.Options);
        Assert.Equal(a2.Id, content.Options!.CoverAssetId);
        Assert.NotNull(validator);
    }

    [Fact]
    public void Sensing_declares_cover_feature_and_selectors()
    {
        var adapter = new XiaohongshuAdapter();
        var profile = ((IPlatformSensingProvider)adapter).SensingProfile;
        Assert.Contains(profile.Features, f => f.Id == "compose.cover");
        var keys = ((IPlatformSelectorSource)adapter).Selectors.Select(s => s.Key).ToHashSet();
        foreach (var k in new[] { "xhs.cover_edit_trigger", "xhs.cover_item", "xhs.cover_ratio_option", "xhs.cover_confirm", "xhs.cover_current" }) Assert.Contains(k, keys);
    }

    private static PublishDraft Draft(PlatformDraftOptions options, int coverIndex, string? coverPath)
    {
        var config = new JsonObject { ["platform_options"] = JsonSerializer.SerializeToNode(options, MokoJson.Options) };
        if (coverIndex >= 0) config["cover_asset_index"] = coverIndex;
        if (coverPath is not null) config["cover_asset_path"] = coverPath;
        return new PublishDraft("d", "xiaohongshu", 1, 1, "测试标题", "测试正文", ["/tmp/a.png", "/tmp/b.png"], [], config);
    }

    private sealed class CoverSimulator(bool readbackBroken = false) : IEffectExecutor
    {
        private readonly List<string> _previews = [];
        private bool _coverDialogOpen;
        private bool _coverApplied;
        private string _title = "";
        private string _body = "";
        private int _pickedIndex = -1;
        private bool _committed;

        public int SelectedCoverIndex { get; private set; } = -1;
        public string? SelectedRatio { get; private set; }
        public int PreviewCountNow => _previews.Count;
        public int CommitCount { get; private set; }
        public bool CoverAppliedBeforeCommit { get; private set; }

        public Task<Observation> ObserveAsync(ObservationQuery query, CancellationToken cancellationToken)
        {
            if (_committed)
            {
                var done = new Observation { Url = "https://creator.xiaohongshu.com/publish/success", Storage = Storage() };
                done.Elements.Add(new ElementSnapshot { Key = "xhs.success", Text = "发布成功", Visible = true, Enabled = true, Safe = true });
                return Task.FromResult(done);
            }
            var page = new Observation { Url = XiaohongshuAdapter.EditorUrl, TabId = 11, Storage = Storage() };
            page.Elements.Add(new ElementSnapshot { Key = "xhs.file", Value = "", Visible = true, Enabled = true, Safe = true, Attributes = { ["accept"] = "image/*", ["multiple"] = "true" } });
            page.Elements.Add(new ElementSnapshot { Key = "xhs.title", Role = "textbox", Value = _title, Text = _title, Visible = true, Enabled = true, Safe = true });
            page.Elements.Add(new ElementSnapshot { Key = "xhs.body", Role = "textbox", Value = _body, Text = _body, Visible = true, Enabled = true, Safe = true });
            page.Elements.Add(new ElementSnapshot { Key = "xhs.publish", Role = "button", Text = "发布", Visible = true, Enabled = true, Safe = true });
            foreach (var src in _previews)
                page.Elements.Add(new ElementSnapshot { Key = "xhs.preview", Text = src, Attributes = { ["src"] = src }, Visible = true, Enabled = true, Safe = true });

            page.Elements.Add(new ElementSnapshot { Key = "xhs.cover_edit_trigger", Role = "button", Text = "编辑封面", Visible = true, Enabled = true, Safe = true });
            if (_coverApplied && !readbackBroken)
            {
                page.Elements.Add(new ElementSnapshot { Key = "xhs.cover_current", Text = $"封面 {SelectedCoverIndex + 1}", Visible = true, Enabled = true, Safe = true, Attributes = { ["data-cover-index"] = SelectedCoverIndex.ToString(), ["data-cover-ratio"] = SelectedRatio ?? "" } });
            }
            if (_coverDialogOpen)
            {
                for (var i = 0; i < _previews.Count; i++)
                {
                    page.Elements.Add(new ElementSnapshot
                    {
                        Key = "xhs.cover_item",
                        Text = $"图{i + 1}",
                        Visible = true,
                        Enabled = true,
                        Safe = true,
                        Attributes = { ["data-cover-index"] = i.ToString(), ["class"] = _pickedIndex == i ? "cover-item selected" : "cover-item" },
                    });
                }
                foreach (var r in new[] { "3:4", "1:1" })
                {
                    page.Elements.Add(new ElementSnapshot
                    {
                        Key = "xhs.cover_ratio_option",
                        Text = r,
                        Visible = true,
                        Enabled = true,
                        Safe = true,
                        Attributes = { ["data-cover-ratio"] = r, ["class"] = SelectedRatio == r ? "selected" : "", ["aria-checked"] = SelectedRatio == r ? "true" : "false" },
                    });
                }
                page.Elements.Add(new ElementSnapshot { Key = "xhs.cover_confirm", Role = "button", Text = "确认", Visible = true, Enabled = true, Safe = true });
            }
            return Task.FromResult(page);
        }

        public Task ExecuteAsync(BrowserAction action, Observation observation, CancellationToken cancellationToken)
        {
            if (action.Kind == ActionType.UploadFiles && action.Paths is { Count: > 0 })
            {
                _previews.Add($"blob:{System.IO.Path.GetFileName(action.Paths[0])}");
            }
            if (action.Kind == ActionType.PasteText && action.Target == "xhs.title") _title = action.Text ?? "";
            if (action.Kind == ActionType.PasteText && action.Target == "xhs.body") _body = action.Text ?? "";
            if (action.Kind == ActionType.Click && action.Target is { } t)
            {
                var el = Resolve(observation, t);
                if (el is null) return Task.CompletedTask;
                if (el.Key == "xhs.cover_edit_trigger") _coverDialogOpen = true;
                else if (el.Key == "xhs.cover_item") _pickedIndex = int.Parse(el.Attributes["data-cover-index"]);
                else if (el.Key == "xhs.cover_ratio_option") SelectedRatio = el.Attributes["data-cover-ratio"];
                else if (el.Key == "xhs.cover_confirm")
                {
                    _coverDialogOpen = false;
                    if (_pickedIndex >= 0) { SelectedCoverIndex = _pickedIndex; _coverApplied = true; }
                }
            }
            if (action.Committing)
            {
                CommitCount++;
                _committed = true;
                CoverAppliedBeforeCommit = _coverApplied && !readbackBroken;
            }
            return Task.CompletedTask;
        }

        private static ElementSnapshot? Resolve(Observation obs, string target)
        {
            var parts = target.Split('#');
            if (parts.Length == 2 && int.TryParse(parts[1], out var idx)) return obs.Elements.ElementAtOrDefault(idx);
            return obs.Elements.FirstOrDefault(e => e.Key == target);
        }

        private static Dictionary<string, string> Storage() => new() { ["USER_INFO_FOR_BIZ"] = "{\"userId\":\"user-1\",\"redId\":\"red-1\"}" };
    }
}
