using System.Text.Json.Nodes;

namespace Moko.Publishing;

public sealed partial class LocalFixtureAdapter : IPlatformAdapter
{
    public PlatformDescriptor Descriptor { get; } = new("local-fixture", "Local fixture", "1.0.0-dotnet", NativeFrames.ProtocolVersion, ["image_text", "fixture"]);

    public PlatformCapability Capability => PlatformCapability.DefaultFor(Descriptor) with
    {
        ShortName = "本地测试",
        MaxMediaCount = 1,
    };

    public IReadOnlyList<ValidationIssue> Validate(PublishDraft draft)
    {
        var issues = new List<ValidationIssue>();
        if (string.IsNullOrWhiteSpace(draft.Title)) issues.Add(new ValidationIssue("title_required", "标题不能为空", "title"));
        if (string.IsNullOrWhiteSpace(draft.Body)) issues.Add(new ValidationIssue("body_required", "正文不能为空", "body"));
        if (draft.AssetIds.Count != 1) issues.Add(new ValidationIssue("one_asset_required", "本地验收需要恰好一张图片", "asset_ids"));
        return issues;
    }

    public AdapterState InitialState(PublishDraft draft) => new("title", new JsonObject
    {
        ["title"] = draft.Title,
        ["body"] = draft.Body,
        ["asset"] = draft.AssetIds.FirstOrDefault(),
    });

    public string? EntryUrl(AdapterState state) => "http://localhost:8765/fixtures/local-editor.html";

    public AdapterDecision Next(AdapterState state, Observation observation)
    {
        if (observation.PageState.GetValueOrDefault("published")?.GetValue<bool>() == true) return AdapterDecision.Succeeded(state, "本地验收流程已完成");
        return state.Step switch
        {
            "title" => Act(state, "body", new BrowserAction { Kind = ActionType.PasteText, Target = "title", Text = state.Data["title"]?.GetValue<string>() }),
            "body" => Act(state, "upload", new BrowserAction { Kind = ActionType.PasteText, Target = "body", Text = state.Data["body"]?.GetValue<string>() }),
            "upload" => Act(state, "publish", new BrowserAction { Kind = ActionType.UploadFiles, Target = "images", Paths = [state.Data["asset"]?.GetValue<string>() ?? ""] }),
            "publish" => Act(state, "confirm", new BrowserAction { Kind = ActionType.Click, Target = "publish", Committing = true }),
            "confirm" => AdapterDecision.NeedsHuman(state, "本地页面未报告流程完成"),
            _ => throw new InvalidDataException($"未知 fixture 步骤：{state.Step}"),
        };
    }

    private static AdapterDecision Act(AdapterState state, string step, BrowserAction action) => AdapterDecision.Act(state with { Step = step }, action);
}
