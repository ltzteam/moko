using System.Text.Json;
using System.Text.Json.Nodes;
using Moko.Application;
using Moko.Publishing;
using Moko.Publishing.Xiaohongshu;
using Xunit;

namespace Moko.Tests;

public sealed class XiaohongshuVideoPublishTests
{
    [Fact]
    public void Mp4_duration_reader_reads_mvhd_duration()
    {
        var path = Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".mp4");
        File.WriteAllBytes(path, BuildMp4(12.5, 1000));
        try
        {
            Assert.Equal(12.5, Mp4DurationReader.TryReadSeconds(path)!.Value, 0.001);
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void Validate_enforces_video_format_count_mix_size_and_duration()
    {
        var adapter = new XiaohongshuAdapter();
        var dir = Path.Combine(Path.GetTempPath(), "moko-video-tests-" + Guid.NewGuid());
        Directory.CreateDirectory(dir);
        var mp4 = Path.Combine(dir, "clip.mp4");
        var png = Path.Combine(dir, "pic.png");
        var avi = Path.Combine(dir, "clip.avi");
        var huge = Path.Combine(dir, "huge.mp4");
        var longMp4 = Path.Combine(dir, "long.mp4");
        try
        {
            File.WriteAllBytes(mp4, BuildMp4(10, 1000));
            File.WriteAllBytes(png, [1, 2, 3]);
            File.WriteAllBytes(avi, BuildMp4(10, 1000));
            File.WriteAllBytes(huge, BuildMp4(10, 1000));
            using (var fs = new FileStream(huge, FileMode.Open, FileAccess.Write)) fs.SetLength(adapter.Capability.MaxVideoBytes + 1);
            File.WriteAllBytes(longMp4, BuildMp4(adapter.Capability.MaxVideoDurationSeconds + 60, 1000));

            Assert.Contains(".mp4", adapter.Capability.AllowedVideoExtensions);
            Assert.DoesNotContain(adapter.Validate(Draft([mp4])), i => i.Field == "asset_ids");

            Assert.Contains(adapter.Validate(Draft([mp4, png])), i => i.Code == "media_mix_invalid");
            Assert.Contains(adapter.Validate(Draft([mp4, mp4])), i => i.Code == "video_count_invalid");
            Assert.Contains(adapter.Validate(Draft([avi])), i => i.Field == "asset_ids");
            Assert.Contains(adapter.Validate(Draft([huge])), i => i.Code == "video_too_large");
            Assert.Contains(adapter.Validate(Draft([longMp4])), i => i.Code == "video_duration_invalid");
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public async Task Video_runner_uploads_once_waits_long_transcode_and_publishes_once()
    {
        var adapter = new XiaohongshuAdapter();
        var path = Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".mp4");
        File.WriteAllBytes(path, BuildMp4(8, 1000));
        try
        {
            var sim = new VideoPageSimulator(transcodePollsBeforeReady: 300);
            var result = await new SerialRunner().RunAsync(adapter, sim, Draft([path]), CancellationToken.None);

            Assert.True(result.Status == PublishTaskStatus.Succeeded, $"{result.Status}: {result.Message}");
            Assert.Equal(1, sim.UploadFilesCount);
            Assert.True(sim.SawVideoEditorUrl);
            Assert.True(sim.TranscodePollsObserved >= 300, $"实际转码轮询数：{sim.TranscodePollsObserved}");
            Assert.Equal(1, sim.CommitCount);
            Assert.Equal(path, sim.UploadedPath);
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public async Task Video_transcode_failure_or_budget_exceeded_never_commits()
    {
        var adapter = new XiaohongshuAdapter();
        var path = Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".mp4");
        File.WriteAllBytes(path, BuildMp4(8, 1000));
        try
        {
            var failSim = new VideoPageSimulator(transcodePollsBeforeReady: 3, failTranscode: true);
            var failResult = await new SerialRunner().RunAsync(adapter, failSim, Draft([path]), CancellationToken.None);
            Assert.Equal(PublishTaskStatus.NeedsHuman, failResult.Status);
            Assert.Equal(0, failSim.CommitCount);

            var budgetSim = new VideoPageSimulator(transcodePollsBeforeReady: 200);
            var draft = Draft([path], new JsonObject { ["transcode_max_attempts"] = 5 });
            var budgetResult = await new SerialRunner().RunAsync(adapter, budgetSim, draft, CancellationToken.None);
            Assert.Equal(PublishTaskStatus.NeedsHuman, budgetResult.Status);
            Assert.Equal(0, budgetSim.CommitCount);
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void Preflight_with_existing_video_preview_does_not_reupload()
    {
        var adapter = new XiaohongshuAdapter();
        var page = VideoPage("测试标题", "测试正文", transcoding: false, ready: true);
        var draft = Draft(["/tmp/clip.mp4"]);
        var state = adapter.InitialState(draft) with { Step = "preflight" };
        var decision = adapter.Next(state, page);
        Assert.NotEqual(ActionType.UploadFiles, decision.Action?.Kind);
        Assert.NotEqual(DecisionType.NeedsHuman, decision.Type);
    }

    [Fact]
    public async Task Asset_storage_imports_video_and_sensing_declares_video_upload_feature()
    {
        using var fixture = new TestStore();
        var mp4 = Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".mp4");
        File.WriteAllBytes(mp4, BuildMp4(6, 1000));
        try
        {
            var asset = await fixture.Assets.ImportAsync(mp4, CancellationToken.None);
            Assert.Equal("video/mp4", asset.MediaType);
            Assert.Equal(new FileInfo(mp4).Length, new FileInfo(asset.Path).Length);

            var adapter = new XiaohongshuAdapter();
            var profile = ((IPlatformSensingProvider)adapter).SensingProfile;
            var feature = profile.Features.Single(f => f.Id == "media.video_upload");
            Assert.Contains("compose_video_editor", feature.ApplicablePageStateIds);
            var url = XiaohongshuAdapter.VideoEditorUrl;
            var obs = VideoPage("", "", false, false) with { Url = url };
            var state = PageStateEvaluator.Evaluate(profile, url, obs, null);
            Assert.Equal("compose_video_editor", state.Id);
            var probe = FeatureTruthEvaluator.Evaluate(feature, profile, state, obs, null, null);
            Assert.Equal("ready", probe.Availability);
        }
        finally { File.Delete(mp4); }
    }

    private static PublishDraft Draft(IReadOnlyList<string> assets, JsonObject? extraConfig = null)
    {
        var config = extraConfig?.DeepClone().AsObject() ?? new JsonObject();
        config["account_id"] = "user-1";
        config["red_id"] = "red-1";
        return new PublishDraft("dv", "xiaohongshu", 1, 1, "测试标题", "测试正文", assets, [], config);
    }

    internal static byte[] BuildMp4(double seconds, uint timescale)
    {
        // mvhd version 0: version/flags(4) + creation(4) + modification(4) + timescale(4) + duration(4) = 20 bytes
        var mvhdBody = new byte[20];
        void WriteU32(byte[] buf, int offset, uint value)
        {
            buf[offset] = (byte)(value >> 24);
            buf[offset + 1] = (byte)(value >> 16);
            buf[offset + 2] = (byte)(value >> 8);
            buf[offset + 3] = (byte)value;
        }
        WriteU32(mvhdBody, 12, timescale);
        WriteU32(mvhdBody, 16, (uint)(seconds * timescale));
        byte[] Box(string type, byte[] body)
        {
            var box = new byte[8 + body.Length];
            WriteU32(box, 0, (uint)box.Length);
            System.Text.Encoding.ASCII.GetBytes(type).CopyTo(box, 4);
            body.CopyTo(box, 8);
            return box;
        }
        return Box("moov", Box("mvhd", mvhdBody));
    }

    private static Observation VideoPage(string title, string body, bool transcoding, bool ready) => new()
    {
        Url = XiaohongshuAdapter.VideoEditorUrl,
        TabId = 55,
        Storage = new Dictionary<string, string> { ["USER_INFO_FOR_BIZ"] = "{\"userId\":\"user-1\",\"redId\":\"red-1\"}" },
        Elements = new List<ElementSnapshot>
        {
            new() { Key = "xhs.title", Role = "textbox", Value = title, Text = title, Visible = true, Enabled = true, Safe = true },
            new() { Key = "xhs.body", Role = "textbox", Value = body, Text = body, Visible = true, Enabled = true, Safe = true },
            new() { Key = "xhs.video_file", Value = "", Visible = true, Enabled = true, Safe = true, Attributes = { ["accept"] = "video/mp4,.mp4", ["multiple"] = "false" } },
            new() { Key = "xhs.publish", Role = "button", Text = "发布", Visible = true, Enabled = ready, Safe = true },
        }.Concat(transcoding ? [new ElementSnapshot { Key = "xhs.transcode_loading", Text = "转码中 60%", Visible = true, Enabled = true, Safe = true }] : [])
          .Concat(ready ? [new ElementSnapshot { Key = "xhs.video_preview", Text = "video", Visible = true, Enabled = true, Safe = true }] : [])
          .ToList(),
    };

    private sealed class VideoPageSimulator(int transcodePollsBeforeReady, bool failTranscode = false) : IEffectExecutor
    {
        private string _url = "https://creator.xiaohongshu.com/publish/publish?source=official&target=image";
        private bool _uploaded;
        private int _remaining;
        private string _title = "";
        private string _body = "";
        private bool _committed;

        public int UploadFilesCount { get; private set; }
        public int CommitCount { get; private set; }
        public int TranscodePollsObserved { get; private set; }
        public bool SawVideoEditorUrl { get; private set; }
        public string? UploadedPath { get; private set; }

        public Task<Observation> ObserveAsync(ObservationQuery query, CancellationToken cancellationToken)
        {
            if (_committed)
            {
                var done = VideoPage("", "", false, true) with { Url = "https://creator.xiaohongshu.com/publish/success" };
                done.Elements.Add(new ElementSnapshot { Key = "xhs.success", Text = "发布成功", Visible = true, Enabled = true, Safe = true });
                return Task.FromResult(done);
            }
            if (_uploaded)
            {
                if (_remaining > 0)
                {
                    _remaining--;
                    TranscodePollsObserved++;
                    return Task.FromResult(VideoPage(_title, _body, transcoding: true, ready: false) with { Url = _url });
                }
                if (failTranscode)
                {
                    var failed = VideoPage(_title, _body, transcoding: false, ready: false) with { Url = _url };
                    failed.Elements.Add(new ElementSnapshot { Key = "xhs.transcode_error", Text = "视频转码失败，请重试", Visible = true, Enabled = true, Safe = true });
                    return Task.FromResult(failed);
                }
            }
            return Task.FromResult(VideoPage(_title, _body, transcoding: false, ready: _uploaded) with { Url = _url });
        }

        public Task ExecuteAsync(BrowserAction action, Observation observation, CancellationToken cancellationToken)
        {
            if (action.Kind == ActionType.Navigate && action.Url is { } u)
            {
                _url = u;
                if (u.Contains("target=video", StringComparison.Ordinal)) SawVideoEditorUrl = true;
            }
            if (action.Kind == ActionType.UploadFiles)
            {
                UploadFilesCount++;
                UploadedPath = action.Paths?.FirstOrDefault();
                _uploaded = true;
                _remaining = transcodePollsBeforeReady;
            }
            if (action.Kind == ActionType.PasteText && action.Target == "xhs.title") _title = action.Text ?? "";
            if (action.Kind == ActionType.PasteText && action.Target == "xhs.body") _body = action.Text ?? "";
            if (action.Committing) { CommitCount++; _committed = true; }
            return Task.CompletedTask;
        }
    }

}
