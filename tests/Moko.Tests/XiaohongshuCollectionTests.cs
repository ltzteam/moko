using System.Text.Json;
using System.Text.Json.Nodes;
using Moko.Application;
using Moko.Domain;
using Moko.Publishing;
using Moko.Publishing.Xiaohongshu;
using Xunit;

namespace Moko.Tests;

public sealed class XiaohongshuCollectionTests
{
    [Fact]
    public void Validate_and_storage_collection_options()
    {
        var adapter = new XiaohongshuAdapter();
        Assert.True(adapter.Capability.SupportsCollection);
        Assert.Contains(adapter.Validate(WithCollection(new PlatformDraftOptions { CollectionName = "合集\n换行" })), i => i.Code == "collection_invalid");
        Assert.Contains(adapter.Validate(WithCollection(new PlatformDraftOptions { CollectionName = null, CreateNewCollection = true })), i => i.Code == "collection_invalid");
        Assert.DoesNotContain(adapter.Validate(WithCollection(new PlatformDraftOptions { CollectionName = "探店合集" })), i => i.Field == "collection");

        using var fixture = new TestStore();
        var session = fixture.Store.CreateSession("合集存储");
        var d = fixture.Store.CreateDraft(session.Id, new DraftContent("标题", "正文", [], [], new PlatformDraftOptions { CollectionName = "探店合集" }), PlatformIds.Xiaohongshu);
        Assert.Equal("探店合集", fixture.Reopen().GetDraft(d.Id)!.Content.Options?.CollectionName);
    }

    [Fact]
    public async Task Runner_joins_existing_collection_and_verifies_chip()
    {
        var adapter = new XiaohongshuAdapter();
        var sim = new CollectionSimulator(existingNames: ["旅行合集", "探店合集"]);
        var path = Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".png");
        await File.WriteAllBytesAsync(path, [1, 2, 3]);
        try
        {
            var result = await new SerialRunner().RunAsync(adapter, sim, Draft(path, new PlatformDraftOptions { CollectionName = "探店合集" }), CancellationToken.None);
            Assert.True(result.Status == PublishTaskStatus.Succeeded, $"{result.Status}: {result.Message}");
            Assert.Equal("探店合集", sim.SelectedCollection);
            Assert.Equal(0, sim.CreateSubmitClicks);
            Assert.Equal(1, sim.Commits);
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public async Task Runner_creates_new_collection_with_name_and_description_then_selects_it()
    {
        var adapter = new XiaohongshuAdapter();
        var sim = new CollectionSimulator(existingNames: ["旅行合集"]);
        var path = Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".png");
        await File.WriteAllBytesAsync(path, [1, 2, 3]);
        try
        {
            var result = await new SerialRunner().RunAsync(adapter, sim, Draft(path, new PlatformDraftOptions
            {
                CollectionName = "周末新系列",
                CreateNewCollection = true,
                CollectionDescription = "每周探索记录",
            }), CancellationToken.None);
            Assert.True(result.Status == PublishTaskStatus.Succeeded, $"{result.Status}: {result.Message}");
            Assert.Equal("周末新系列", sim.SelectedCollection);
            Assert.Equal("每周探索记录", sim.CreatedDescription);
            Assert.Equal(1, sim.CreateSubmitClicks);
            Assert.True(sim.PublishCommitAfterCollectionCreated);
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public async Task Duplicate_or_missing_collection_never_commits()
    {
        var adapter = new XiaohongshuAdapter();
        var path = Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".png");
        await File.WriteAllBytesAsync(path, [1, 2, 3]);
        try
        {
            var dupSim = new CollectionSimulator(existingNames: ["同名", "同名"]);
            var r1 = await new SerialRunner().RunAsync(adapter, dupSim, Draft(path, new PlatformDraftOptions { CollectionName = "同名" }), CancellationToken.None);
            Assert.Equal(PublishTaskStatus.NeedsHuman, r1.Status);
            Assert.Equal(0, dupSim.OptionClicks);
            Assert.Equal(0, dupSim.Commits);

            var missingSim = new CollectionSimulator(existingNames: ["其他合集"]);
            var r2 = await new SerialRunner().RunAsync(adapter, missingSim, Draft(path, new PlatformDraftOptions { CollectionName = "找不到的合集" }), CancellationToken.None);
            Assert.Equal(PublishTaskStatus.NeedsHuman, r2.Status);
            Assert.Equal(0, missingSim.OptionClicks);
            Assert.Equal(0, missingSim.Commits);
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void Dialog_text_still_triggers_guard_and_collection_selectors_are_not_protected_commit()
    {
        var adapter = new XiaohongshuAdapter();
        var profile = ((IPlatformSensingProvider)adapter).SensingProfile;
        Assert.Contains(profile.Features, f => f.Id == "compose.collection");
        Assert.DoesNotContain("xhs.collection_create_submit", profile.ProtectedCommitSelectorKeys);
        Assert.DoesNotContain("xhs.collection_option", profile.ProtectedCommitSelectorKeys);

        var guardPage = new Observation
        {
            Url = XiaohongshuAdapter.EditorUrl,
            PageState = new Dictionary<string, JsonNode?> { ["dialog_text"] = "安全验证" },
        };
        var state = adapter.InitialState(Draft("/tmp/a.png", new PlatformDraftOptions { CollectionName = "探店合集" })) with { Step = "collection" };
        var decision = adapter.Next(state, guardPage);
        Assert.Equal(DecisionType.NeedsHuman, decision.Type);
        Assert.Null(decision.Action);
    }

    private static PublishDraft WithCollection(PlatformDraftOptions options) => new(
        "d", "xiaohongshu", 1, 1, "测试标题", "测试正文", ["/tmp/a.png"], [],
        new JsonObject { ["platform_options"] = JsonSerializer.SerializeToNode(options, MokoJson.Options) });

    private static PublishDraft Draft(string img, PlatformDraftOptions options) => new(
        "d", "xiaohongshu", 1, 1, "测试标题", "测试正文", [img], [],
        new JsonObject
        {
            ["account_id"] = "user-1",
            ["red_id"] = "red-1",
            ["platform_options"] = JsonSerializer.SerializeToNode(options, MokoJson.Options),
        });

    private sealed class CollectionSimulator(List<string> existingNames) : IEffectExecutor
    {
        private readonly List<string> _names = new(existingNames);
        private bool _panelOpen;
        private bool _createFormOpen;
        private string _nameInput = "";
        private string _descInput = "";
        private bool _uploaded;
        private string _title = "";
        private string _body = "";
        private bool _committed;
        private bool _collectionAppliedBeforeCommit;

        public string? SelectedCollection { get; private set; }
        public string? CreatedDescription { get; private set; }
        public int OptionClicks { get; private set; }
        public int CreateSubmitClicks { get; private set; }
        public int Commits { get; private set; }
        public bool PublishCommitAfterCollectionCreated => _collectionAppliedBeforeCommit;

        public Task<Observation> ObserveAsync(ObservationQuery query, CancellationToken cancellationToken)
        {
            if (_committed)
            {
                var done = new Observation { Url = "https://creator.xiaohongshu.com/publish/success", Storage = Storage() };
                done.Elements.Add(new ElementSnapshot { Key = "xhs.success", Text = "发布成功", Visible = true, Enabled = true, Safe = true });
                return Task.FromResult(done);
            }
            var page = new Observation { Url = XiaohongshuAdapter.EditorUrl, TabId = 61, Storage = Storage() };
            page.Elements.Add(new ElementSnapshot { Key = "xhs.file", Visible = true, Enabled = true, Safe = true, Attributes = { ["accept"] = "image/*" } });
            page.Elements.Add(new ElementSnapshot { Key = "xhs.title", Role = "textbox", Value = _title, Visible = true, Enabled = true, Safe = true });
            page.Elements.Add(new ElementSnapshot { Key = "xhs.body", Role = "textbox", Value = _body, Visible = true, Enabled = true, Safe = true });
            page.Elements.Add(new ElementSnapshot { Key = "xhs.publish", Role = "button", Text = "发布", Visible = true, Enabled = true, Safe = true });
            if (_uploaded) page.Elements.Add(new ElementSnapshot { Key = "xhs.preview", Text = "blob:c", Attributes = { ["src"] = "blob:c" }, Visible = true, Enabled = true, Safe = true });
            page.Elements.Add(new ElementSnapshot { Key = "xhs.collection_trigger", Role = "button", Text = "选择合集", Visible = true, Enabled = true, Safe = true });
            if (SelectedCollection is not null)
                page.Elements.Add(new ElementSnapshot { Key = "xhs.collection_selected", Text = SelectedCollection, Visible = true, Enabled = true, Safe = true });

            if (_panelOpen)
            {
                foreach (var name in _names)
                    page.Elements.Add(new ElementSnapshot { Key = "xhs.collection_option", Text = name, Visible = true, Enabled = true, Safe = true, Attributes = { ["data-collection-name"] = name, ["class"] = "collection-option" } });
                page.Elements.Add(new ElementSnapshot { Key = "xhs.collection_new_trigger", Role = "button", Text = "新建合集", Visible = true, Enabled = true, Safe = true });
            }
            if (_createFormOpen)
            {
                page.Elements.Add(new ElementSnapshot { Key = "xhs.collection_name_input", Value = _nameInput, Visible = true, Enabled = true, Safe = true });
                page.Elements.Add(new ElementSnapshot { Key = "xhs.collection_desc_input", Value = _descInput, Visible = true, Enabled = true, Safe = true });
                page.Elements.Add(new ElementSnapshot { Key = "xhs.collection_create_submit", Role = "button", Text = "创建", Visible = true, Enabled = true, Safe = true });
            }
            return Task.FromResult(page);
        }

        public Task ExecuteAsync(BrowserAction action, Observation observation, CancellationToken cancellationToken)
        {
            if (action.Kind == ActionType.UploadFiles) _uploaded = true;
            if (action.Kind == ActionType.PasteText)
            {
                if (action.Target == "xhs.title") _title = action.Text ?? "";
                if (action.Target == "xhs.body") _body = action.Text ?? "";
                if (action.Target == "xhs.collection_name_input") _nameInput = action.Text ?? "";
                if (action.Target == "xhs.collection_desc_input") _descInput = action.Text ?? "";
            }
            if (action.Kind == ActionType.Click && action.Target is { } t)
            {
                var parts = t.Split('#');
                var el = parts.Length == 2 && int.TryParse(parts[1], out var idx) ? observation.Elements.ElementAtOrDefault(idx) : observation.Elements.FirstOrDefault(e => e.Key == t);
                if (el is not null)
                {
                    if (el.Key == "xhs.collection_trigger") _panelOpen = !_panelOpen;
                    else if (el.Key == "xhs.collection_new_trigger") _createFormOpen = true;
                    else if (el.Key == "xhs.collection_option")
                    {
                        OptionClicks++;
                        SelectedCollection = el.Attributes["data-collection-name"];
                        _panelOpen = false;
                    }
                    else if (el.Key == "xhs.collection_create_submit")
                    {
                        CreateSubmitClicks++;
                        if (_nameInput.Length > 0 && !_names.Contains(_nameInput))
                        {
                            _names.Add(_nameInput);
                            CreatedDescription = _descInput;
                            SelectedCollection = _nameInput;
                            _createFormOpen = false;
                            _panelOpen = false;
                        }
                    }
                }
            }
            if (action.Committing)
            {
                Commits++;
                _collectionAppliedBeforeCommit = SelectedCollection is not null;
                _committed = true;
            }
            return Task.CompletedTask;
        }

        private static Dictionary<string, string> Storage() => new() { ["USER_INFO_FOR_BIZ"] = "{\"userId\":\"user-1\",\"redId\":\"red-1\"}" };
    }
}
