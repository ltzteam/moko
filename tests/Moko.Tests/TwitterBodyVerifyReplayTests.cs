using System.Text.Json;
using Moko.Publishing;
using Moko.Publishing.Twitter;
using Xunit;

namespace Moko.Tests;

public sealed class TwitterBodyVerifyReplayTests
{
    private const string Body =
        "花了半年时间，我一个人做完了这款 Mac App。\n\n做 AirMirror 的念头很朴素：每次想把 iPhone 画面投到 Mac 上，都要被各种弹窗、水印和断连折磨一遍。既然没人做好，那就自己做一个。\n\n但真上手才发现，独立开发没有想象中浪漫👇";
    private static readonly string[] Tags = ["mac", "macos", "airmirror"];

    private static Observation LoadObs() =>
        JsonSerializer.Deserialize<Observation>(
            File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", "recorded-bodyverify.json")), MokoJson.Options)!;

    private static PublishDraft DraftWith3Images(string[] paths, System.Text.Json.Nodes.JsonObject? config = null) =>
        new("draft-bodyverify", "twitter", 1, 1, null, Body, paths, Tags, config ?? new System.Text.Json.Nodes.JsonObject { ["editor_url"] = TwitterAdapter.HomeUrl });

    [Fact]
    public void Preflight_bodyverify_review_all_accept_real_draftjs_blank_line_spacing_and_commit_once()
    {
        var obs = LoadObs();
        var bodyField = obs.Elements.First(e => e.Key == "twitter.body");
        Assert.Contains("\n\n\n", bodyField.Value, StringComparison.Ordinal); // 确为真实多一个换行的回读

        var adapter = new TwitterAdapter();
        var draft = DraftWith3Images(new string[3]);
        var state = adapter.InitialState(draft) with { Step = "preflight" };

        // Preflight 认出弹窗中已贴的正文就是当前草稿（不报“已有其他内容”）
        var pf = adapter.Next(state, obs);
        Assert.True(pf.Type == DecisionType.Act, $"{pf.Type}: {pf.Message}");
        Assert.Equal("upload", pf.State.Step);

        var up = adapter.Next(pf.State, obs);
        Assert.Equal("body", up.State.Step);

        // 已贴正文与目标一致 → 直接进 review，不重复粘贴
        var bodyStep = adapter.Next(up.State, obs);
        Assert.Equal("review", bodyStep.State.Step);
        Assert.Equal(ActionType.Wait, bodyStep.Action!.Kind);

        // Review 复核通过，发出唯一一次提交点击
        var review = adapter.Next(bodyStep.State, obs);
        Assert.True(review.Type == DecisionType.Act, $"{review.Type}: {review.Message}");
        Assert.True(review.Action!.Committing);
        Assert.Equal("twitter.post", review.Action.Target);
    }

    [Fact]
    public async Task Full_serial_runner_flow_completes_from_stuck_observation()
    {
        using var tmp = new TempImages(3);
        var recorded = LoadObs();
        var executor = new SpacedReadbackExecutor(recorded, tmp.Paths.Length);
        var adapter = new TwitterAdapter();

        var result = await new SerialRunner().RunAsync(adapter, executor, DraftWith3Images(tmp.Paths), CancellationToken.None);

        Assert.True(result.Status == PublishTaskStatus.Succeeded, $"{result.Status}: {result.Message}");
        Assert.Single(executor.Actions, a => a.Committing);
    }

    [Fact]
    public void Whitespace_tolerance_does_not_allow_missing_or_extra_words()
    {
        var obs = LoadObs();
        var adapter = new TwitterAdapter();
        var draft = DraftWith3Images([]);

        // 缺一个词（内容不完整）时必须拦截而不是继续
        var missingWord = obs.DeepCopy();
        missingWord.Elements.First(e => e.Key == "twitter.body").Value = Body.Replace("Mac App", "App") + "\n#mac #macos #airmirror";
        var b1 = adapter.Next(adapter.InitialState(draft) with { Step = "body_verify" }, missingWord);
        Assert.Equal(DecisionType.Act, b1.Type); // 还在等补齐，不进入 review
        Assert.Equal("body_verify", b1.State.Step);

        // 多出别的文字（用户手动改过）在 body 决策步直接拦截不覆盖
        var extraWord = obs.DeepCopy();
        extraWord.Elements.First(e => e.Key == "twitter.body").Value = "额外加了一段别的内容。" + Body;
        var b2 = adapter.Next(adapter.InitialState(draft) with { Step = "body" }, extraWord);
        Assert.Equal(DecisionType.NeedsHuman, b2.Type);
    }

    private sealed class TempImages : IDisposable
    {
        public string[] Paths { get; }
        public TempImages(int count)
        {
            Paths = Enumerable.Range(1, count).Select(i =>
            {
                var p = Path.Combine(Path.GetTempPath(), $"moko-bv-replay-{Guid.NewGuid()}-{i}.png");
                File.WriteAllBytes(p, [137, 80, 78, 71, (byte)i]);
                return p;
            }).ToArray();
        }
        public void Dispose() { foreach (var p in Paths) { try { File.Delete(p); } catch { } } }
    }

    private sealed class SpacedReadbackExecutor(Observation baseObs, int expectedPreviews) : IEffectExecutor
    {
        private string _body = "";
        private int _previews = expectedPreviews; // 图片已在弹窗内（模拟已上传完毕场景）
        private bool _posted;
        public List<BrowserAction> Actions { get; } = [];

        public Task BeforeTaskAsync(string? entryUrl, CancellationToken cancellationToken) => Task.CompletedTask;

        public Task<Observation> ObserveAsync(ObservationQuery query, CancellationToken cancellationToken)
        {
            var copy = baseObs with { Url = "https://x.com/compose/post" };
            var body = copy.Elements.First(e => e.Key == "twitter.body");
            // 模拟旧 content.js 在空段落处多读出 1 个换行的行为：只替换真正的空行，不动单行换行
            body.Value = _body.Replace("\n\n", "\n\n\n", StringComparison.Ordinal);
            var previews = copy.Elements.Where(e => e.Key == "twitter.preview").Take(_previews).ToList();
            var others = copy.Elements.Where(e => e.Key != "twitter.preview" && e.Key != "twitter.toast").ToList();
            others.AddRange(previews);
            if (_posted) others.Add(new ElementSnapshot { Key = "twitter.toast", Text = "Your post was sent. View", Visible = true, Enabled = true, Bounds = new Rect(200, 10, 250, 40) });
            return Task.FromResult(copy with { Elements = others });
        }

        public Task ExecuteAsync(BrowserAction action, Observation observation, CancellationToken cancellationToken)
        {
            Actions.Add(action);
            if (action.Kind == ActionType.PasteText) _body = action.Text ?? "";
            if (action.Kind == ActionType.InsertText) _body += action.Text ?? "";
            if (action.Kind == ActionType.UploadFiles) _previews += action.Paths!.Count;
            if (action.Committing) _posted = true;
            return Task.CompletedTask;
        }
    }
}
