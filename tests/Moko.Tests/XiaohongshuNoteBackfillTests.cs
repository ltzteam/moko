using System.Text.Json;
using System.Text.Json.Nodes;
using Moko.Application;
using Moko.Domain;
using Moko.Infrastructure;
using Moko.Publishing;
using Moko.Publishing.Xiaohongshu;
using Xunit;

namespace Moko.Tests;

public sealed class XiaohongshuNoteBackfillTests
{
    private const string NoteIdA = "66ab12cd34ef567890123456";
    private const string NoteIdB = "77cd34ef56ab789012345678";

    [Fact]
    public void Pure_match_finds_unique_note_by_title_and_reads_audit_status()
    {
        var page = ManagePage();
        AddRow(page, "测试标题：第一条\n2026-12-26 18:00\n审核中", $"https://www.xiaohongshu.com/explore/{NoteIdA}");
        AddRow(page, "别的标题\n2026-12-26 17:00\n已发布", $"https://www.xiaohongshu.com/explore/{NoteIdB}");

        var match = XiaohongshuNoteLookup.FindUniqueNoteMatch(page, "user-1", "测试标题：第一条", "正文");
        Assert.NotNull(match);
        Assert.Equal(NoteIdA, match!.NoteId);
        Assert.Equal($"https://www.xiaohongshu.com/explore/{NoteIdA}", match.Url);
        Assert.Equal("reviewing", match.AuditStatus);
        Assert.Equal("审核中", match.AuditStatusLabel);

        var publishedMatch = XiaohongshuNoteLookup.FindUniqueNoteMatch(page, "user-1", "别的标题", "");
        Assert.NotNull(publishedMatch);
        Assert.Equal("published", publishedMatch!.AuditStatus);
    }

    [Fact]
    public void Pure_match_deduplicates_same_note_nodes_but_rejects_ambiguous_or_wrong_account()
    {
        var page = ManagePage();
        AddRow(page, "测试标题 审核中", $"https://www.xiaohongshu.com/explore/{NoteIdA}");
        AddRow(page, "测试标题 审核中（封面链接副本）", $"https://www.xiaohongshu.com/explore/{NoteIdA}?xsec_token=abc");
        var deduped = XiaohongshuNoteLookup.FindUniqueNoteMatch(page, "user-1", "测试标题", "");
        Assert.NotNull(deduped);
        Assert.Equal(NoteIdA, deduped!.NoteId);

        // 两个不同笔记 ID 同名 -> 歧义，绝不猜测
        AddRow(page, "测试标题 另一篇", $"https://www.xiaohongshu.com/explore/{NoteIdB}");
        Assert.Null(XiaohongshuNoteLookup.FindUniqueNoteMatch(page, "user-1", "测试标题", ""));

        // 0 条匹配 -> null
        Assert.Null(XiaohongshuNoteLookup.FindUniqueNoteMatch(page, "user-1", "完全不存在的标题", ""));

        // 账号不一致 -> null
        var onePage = ManagePage();
        AddRow(onePage, "测试标题 审核中", $"https://www.xiaohongshu.com/explore/{NoteIdA}");
        Assert.Null(XiaohongshuNoteLookup.FindUniqueNoteMatch(onePage, "other-account", "测试标题", ""));

        // 没有合法 note_id 的节点不产出猜测 URL
        var noIdPage = ManagePage();
        AddRow(noIdPage, "测试标题 审核中", "https://www.xiaohongshu.com/creator/notemanage");
        Assert.Null(XiaohongshuNoteLookup.FindUniqueNoteMatch(noIdPage, "user-1", "测试标题", ""));
    }

    [Fact]
    public void Sensing_profile_has_note_management_page_and_excludes_compose_post()
    {
        var adapter = new XiaohongshuAdapter();
        var profile = ((IPlatformSensingProvider)adapter).SensingProfile;
        var url = XiaohongshuNoteLookup.NoteManagementUrl;
        var obs = ManagePage() with { Url = url };
        var state = PageStateEvaluator.Evaluate(profile, url, obs, null);
        Assert.Equal("note_management", state.Id);

        var compose = profile.Features.Single(f => f.Id == "compose.post");
        var composeProbe = FeatureTruthEvaluator.Evaluate(compose, profile, state, obs, null, null);
        Assert.NotEqual("ready", composeProbe.Availability);

        Assert.Contains(profile.Features, f => f.Id == "notes.manage" && f.ApplicablePageStateIds.Contains("note_management"));
    }

    [Fact]
    public async Task Runner_and_store_backfill_url_and_platform_status_from_lookup_tab()
    {
        using var fixture = new TestStore();
        var path = Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".png");
        await File.WriteAllBytesAsync(path, [1, 2, 3]);
        var asset = fixture.Store.RegisterAsset(path, "a.png", "image/png", 3);
        var session = fixture.Store.CreateSession("回查");
        var draft = fixture.Store.CreateDraft(session.Id, new DraftContent("测试标题", "测试正文", [], [asset.Id]), PlatformIds.Xiaohongshu);
        var batch = fixture.Store.PrepareBatch(draft.CreationId, [draft.Id]);
        var confirmation = batch.Confirmations.Single();
        // 明确目标账号（模拟账号核对后）
        var tasks = fixture.Store.ConfirmBatchPublish(batch.Batch.Id, [confirmation.Id]);
        var task = tasks.Single();

        var exec = new BackfillSimulatedExecutor(
            publishTabId: 42,
            lookupTabId: 777,
            populateRows: page => AddRow(page, "测试标题\n审核中", $"https://www.xiaohongshu.com/explore/{NoteIdA}"),
            includeDirectIdOnSuccess: false);
        var adapter = new XiaohongshuAdapter();
        var taskRunner = new PublishTaskRunner(fixture.Store, new SerialRunner(), exec, new Dictionary<string, IPlatformAdapter> { ["xiaohongshu"] = adapter });
        var result = await taskRunner.ExecuteAsync(task, CancellationToken.None);

        Assert.Equal(PublishTaskStatus.Succeeded, result.Status);
        Assert.Equal($"https://www.xiaohongshu.com/explore/{NoteIdA}", result.PublishedUrl);
        Assert.Equal(NoteIdA, result.ExternalContentId);
        Assert.Equal("reviewing", result.PlatformStatus);
        Assert.True(exec.SawLookupNavigation);
        Assert.True(exec.AllPostNavigateReadsPinnedToLookupTab);

        fixture.Store.CompletePublish(new PublishCompletion(
            task.Id, PublishRunStatus.Submitted, MokoJson.Serialize(result.State), result.Message, true, [], result.PublishedUrl, result.ExternalContentId, result.PlatformStatus));
        var savedTask = fixture.Store.GetPublishTask(task.Id)!;
        Assert.Equal($"https://www.xiaohongshu.com/explore/{NoteIdA}", savedTask.PublishedUrl);
        Assert.Equal("reviewing", savedTask.PlatformStatus);
        Assert.Equal($"https://www.xiaohongshu.com/explore/{NoteIdA}", fixture.Store.GetDraft(draft.Id)!.PublishedUrl);
        Assert.Equal(NoteIdA, fixture.Store.GetDraft(draft.Id)!.PlatformContentId);
        File.Delete(path);
    }

    [Fact]
    public async Task Ambiguous_or_failed_lookup_keeps_task_succeeded_without_guessing_url()
    {
        using var fixture = new TestStore();
        var path = Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".png");
        await File.WriteAllBytesAsync(path, [1, 2, 3]);
        var asset = fixture.Store.RegisterAsset(path, "a.png", "image/png", 3);
        var session = fixture.Store.CreateSession("歧义回查");
        var draft = fixture.Store.CreateDraft(session.Id, new DraftContent("测试标题", "测试正文", [], [asset.Id]), PlatformIds.Xiaohongshu);
        var batch = fixture.Store.PrepareBatch(draft.CreationId, [draft.Id]);
        var task = fixture.Store.ConfirmBatchPublish(batch.Batch.Id, [batch.Confirmations.Single().Id]).Single();

        var ambiguous = new BackfillSimulatedExecutor(42, 777, page =>
        {
            AddRow(page, "测试标题 A\n已发布", $"https://www.xiaohongshu.com/explore/{NoteIdA}");
            AddRow(page, "测试标题 B\n已发布", $"https://www.xiaohongshu.com/explore/{NoteIdB}");
        }, false);
        var runner = new PublishTaskRunner(fixture.Store, new SerialRunner(), ambiguous, new Dictionary<string, IPlatformAdapter> { ["xiaohongshu"] = new XiaohongshuAdapter() });
        var result = await runner.ExecuteAsync(task, CancellationToken.None);
        Assert.Equal(PublishTaskStatus.Succeeded, result.Status);
        Assert.Null(result.PublishedUrl);

        var throwing = new BackfillSimulatedExecutor(42, 777, _ => throw new TimeoutException("lookup timeout"), false);
        var runner2 = new PublishTaskRunner(fixture.Store, new SerialRunner(), throwing, new Dictionary<string, IPlatformAdapter> { ["xiaohongshu"] = new XiaohongshuAdapter() });
        var result2 = await runner2.ExecuteAsync(task, CancellationToken.None);
        Assert.Equal(PublishTaskStatus.Succeeded, result2.Status);
        Assert.Null(result2.PublishedUrl);
        File.Delete(path);
    }

    [Fact]
    public async Task Direct_note_id_extracted_on_success_page_is_not_overwritten()
    {
        using var fixture = new TestStore();
        var path = Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".png");
        await File.WriteAllBytesAsync(path, [1, 2, 3]);
        var asset = fixture.Store.RegisterAsset(path, "a.png", "image/png", 3);
        var session = fixture.Store.CreateSession("直链优先");
        var draft = fixture.Store.CreateDraft(session.Id, new DraftContent("测试标题", "测试正文", [], [asset.Id]), PlatformIds.Xiaohongshu);
        var batch = fixture.Store.PrepareBatch(draft.CreationId, [draft.Id]);
        var task = fixture.Store.ConfirmBatchPublish(batch.Batch.Id, [batch.Confirmations.Single().Id]).Single();

        var exec = new BackfillSimulatedExecutor(42, 777, page => AddRow(page, "测试标题\n已发布", $"https://www.xiaohongshu.com/explore/{NoteIdB}"), includeDirectIdOnSuccess: true);
        var runner = new PublishTaskRunner(fixture.Store, new SerialRunner(), exec, new Dictionary<string, IPlatformAdapter> { ["xiaohongshu"] = new XiaohongshuAdapter() });
        var result = await runner.ExecuteAsync(task, CancellationToken.None);
        Assert.Equal(PublishTaskStatus.Succeeded, result.Status);
        Assert.Equal($"https://www.xiaohongshu.com/explore/{NoteIdA}", result.PublishedUrl);
        Assert.False(exec.SawLookupNavigation, "已拿到真实笔记链接时不应再为 URL 做导航回查");
        File.Delete(path);
    }

    private static Observation ManagePage() => new()
    {
        Url = XiaohongshuNoteLookup.NoteManagementUrl,
        TabId = 777,
        Storage = new Dictionary<string, string>
        {
            ["USER_INFO_FOR_BIZ"] = "{\"userId\":\"user-1\",\"redId\":\"red-1\"}",
        },
    };

    private static void AddRow(Observation page, string text, string href)
    {
        var attrs = new Dictionary<string, string> { ["class"] = "note-list-item" };
        if (!string.IsNullOrWhiteSpace(href)) attrs["href"] = href;
        page.Elements.Add(new ElementSnapshot
        {
            Key = "xhs.note_row",
            Text = text,
            Visible = true,
            Enabled = true,
            Safe = true,
            Attributes = attrs,
        });
    }

    private sealed class BackfillSimulatedExecutor(ulong publishTabId, ulong lookupTabId, Action<Observation> populateRows, bool includeDirectIdOnSuccess) : IEffectExecutor
    {
        private bool _navigatedToManage;
        private bool _published;
        private string _title = "";
        private string _body = "";
        private bool _uploaded;

        public List<BrowserAction> Actions { get; } = [];
        public bool SawLookupNavigation { get; private set; }
        public bool AllPostNavigateReadsPinnedToLookupTab => _pinnedFailures == 0;
        private int _pinnedFailures;
        private bool _lookupReadSeen;

        public Task<Observation> ObserveAsync(ObservationQuery query, CancellationToken cancellationToken)
        {
            if (_navigatedToManage)
            {
                if (query.TabId == publishTabId || (_lookupReadSeen && query.TabId != lookupTabId)) _pinnedFailures++;
                _lookupReadSeen = true;
                var page = new Observation { Url = XiaohongshuNoteLookup.NoteManagementUrl, TabId = lookupTabId, Query = query, Storage = new Dictionary<string, string> { ["USER_INFO_FOR_BIZ"] = "{\"userId\":\"user-1\",\"redId\":\"red-1\"}" } };
                populateRows(page);
                return Task.FromResult(page);
            }

            if (_published)
            {
                var done = new Observation { Url = "https://creator.xiaohongshu.com/publish/success", TabId = publishTabId, Storage = new Dictionary<string, string> { ["USER_INFO_FOR_BIZ"] = "{\"userId\":\"user-1\",\"redId\":\"red-1\"}" } };
                var successNode = new ElementSnapshot { Key = "xhs.success", Text = "发布成功", Visible = true, Enabled = true, Safe = true };
                if (includeDirectIdOnSuccess) successNode.Attributes["href"] = $"https://www.xiaohongshu.com/explore/{NoteIdA}";
                done.Elements.Add(successNode);
                return Task.FromResult(done);
            }

            var editor = JsonSerializer.Deserialize<Observation>(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", "synthetic-editor.json")), MokoJson.Options)! with { TabId = publishTabId };
            editor.Elements.Single(e => e.Key == "xhs.title").Value = _title;
            editor.Elements.Single(e => e.Key == "xhs.body").Value = _body;
            if (_uploaded) editor.Elements.Add(new ElementSnapshot { Key = "xhs.preview", Text = "blob:one", Attributes = { ["src"] = "blob:one" }, Visible = true, Enabled = true, Safe = true });
            editor.Elements.Add(new ElementSnapshot
            {
                Key = "xhs.schedule_switch",
                Role = "switch",
                Visible = true,
                Enabled = true,
                Safe = true,
                Attributes = { ["class"] = "d-switch", ["aria-checked"] = "false" },
            });
            return Task.FromResult(editor);
        }

        public Task ExecuteAsync(BrowserAction action, Observation observation, CancellationToken cancellationToken)
        {
            Actions.Add(action);
            if (action.Kind == ActionType.UploadFiles) _uploaded = true;
            if (action.Kind == ActionType.PasteText && action.Target == "xhs.title") _title = action.Text ?? "";
            if (action.Kind == ActionType.PasteText && action.Target == "xhs.body") _body = action.Text ?? "";
            if (action.Committing) _published = true;
            if (action.Kind == ActionType.Navigate && action.Url == XiaohongshuNoteLookup.NoteManagementUrl)
            {
                _navigatedToManage = true;
                SawLookupNavigation = true;
            }
            return Task.CompletedTask;
        }
    }
}
