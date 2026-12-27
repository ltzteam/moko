using System.Text.Json;
using System.Text.Json.Nodes;
using Moko.Application;
using Moko.Domain;
using Moko.Infrastructure;
using Moko.Publishing;
using Moko.Publishing.Xiaohongshu;
using Xunit;

namespace Moko.Tests;

public sealed class PlatformOptionsScheduleTests
{
    [Fact]
    public void Validate_checks_schedule_enabled_time_bounds()
    {
        var adapter = new XiaohongshuAdapter();
        var validTime = DateTimeOffset.UtcNow.AddHours(3);
        var validDraft = WithOptions(new PlatformDraftOptions(ScheduleEnabled: true, ScheduleTime: validTime));
        Assert.DoesNotContain(adapter.Validate(validDraft), issue => issue.Code == "schedule_time_invalid");

        Assert.Contains(adapter.Validate(WithOptions(new PlatformDraftOptions(ScheduleEnabled: true, ScheduleTime: DateTimeOffset.UtcNow.AddMinutes(5)))), issue => issue.Code == "schedule_time_invalid");
        Assert.Contains(adapter.Validate(WithOptions(new PlatformDraftOptions(ScheduleEnabled: true, ScheduleTime: DateTimeOffset.UtcNow.AddDays(-1)))), issue => issue.Code == "schedule_time_invalid");
        Assert.Contains(adapter.Validate(WithOptions(new PlatformDraftOptions(ScheduleEnabled: true, ScheduleTime: DateTimeOffset.UtcNow.AddDays(10)))), issue => issue.Code == "schedule_time_invalid");
        Assert.Contains(adapter.Validate(WithOptions(new PlatformDraftOptions(ScheduleEnabled: true, ScheduleTime: null))), issue => issue.Code == "schedule_time_invalid");

        // 未开启定时时忽略残留时间，不报定时错误
        Assert.DoesNotContain(adapter.Validate(WithOptions(new PlatformDraftOptions(ScheduleEnabled: false, ScheduleTime: DateTimeOffset.UtcNow.AddDays(-1)))), issue => issue.Code == "schedule_time_invalid");
        Assert.True(adapter.Capability.SupportsSchedule);
        Assert.False(new Moko.Publishing.Twitter.TwitterAdapter().Capability.SupportsSchedule);
    }

    [Fact]
    public void Options_roundtrip_sqlite_undo_reopen_and_confirmation_snapshot()
    {
        using var fixture = new TestStore();
        var assetPath = Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".png");
        File.WriteAllBytes(assetPath, [1, 2, 3]);
        var asset = fixture.Store.RegisterAsset(assetPath, "a.png", "image/png", 3);
        var session = fixture.Store.CreateSession("定时测试");
        var draft = fixture.Store.CreateDraft(session.Id, new DraftContent("测试标题", "测试正文", [], [asset.Id]), PlatformIds.Xiaohongshu);
        Assert.Null(draft.Content.Options);

        var when = DateTimeOffset.UtcNow.AddHours(4);
        var updated = fixture.Creations.UpdateByAi(draft.Id, draft.Revision, draft.Content with
        {
            Options = new PlatformDraftOptions(ScheduleEnabled: true, ScheduleTime: when),
        }, "设置定时");

        Assert.True(updated.Content.Options!.ScheduleEnabled);
        Assert.Equal(when.ToUniversalTime(), updated.Content.Options.ScheduleTime!.Value.ToUniversalTime());

        var reopened = fixture.Reopen().GetDraft(draft.Id)!;
        Assert.True(reopened.Content.Options!.ScheduleEnabled);
        Assert.Equal(updated.Content.Options.ScheduleTime, reopened.Content.Options.ScheduleTime);

        // AI 撤销恢复此前未设置定时的状态
        var undone = fixture.Creations.UndoLatestAi(draft.Id);
        Assert.False(undone.Content.Options?.ScheduleEnabled ?? false);

        // 设置回定时后准备确认：快照与 revision 绑定，再改定时会使旧确认失效
        var scheduled = fixture.Creations.UpdateManually(undone.Id, undone.Revision, undone.Content with
        {
            Options = new PlatformDraftOptions(ScheduleEnabled: true, ScheduleTime: when.AddHours(1)),
        });
        var confirmation = fixture.Store.PreparePublish(scheduled.Id, scheduled.Revision);
        var storedConf = fixture.Store.GetPublishConfirmation(confirmation.Id)!;
        Assert.True(storedConf.Snapshot.Options!.ScheduleEnabled);
        Assert.Equal(when.AddHours(1).ToUniversalTime(), storedConf.Snapshot.Options.ScheduleTime!.Value.ToUniversalTime());

        var changedAfterConfirm = fixture.Creations.UpdateManually(scheduled.Id, scheduled.Revision, scheduled.Content with
        {
            Options = new PlatformDraftOptions(ScheduleEnabled: true, ScheduleTime: when.AddHours(2)),
        });
        Assert.Throws<RevisionConflictException>(() => fixture.Store.PreparePublish(changedAfterConfirm.Id, scheduled.Revision));
        File.Delete(assetPath);
    }

    [Fact]
    public void Cross_platform_sync_preserves_target_options_without_leaking_to_twitter()
    {
        using var fixture = new TestStore();
        var path = Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".png");
        File.WriteAllBytes(path, [1, 2, 3]);
        var asset = fixture.Store.RegisterAsset(path, "a.png", "image/png", 3);
        var session = fixture.Store.CreateSession("跨平台隔离");
        var xhs = fixture.Store.CreateDraft(session.Id, new DraftContent("标题", "正文", [], [asset.Id],
            new PlatformDraftOptions(ScheduleEnabled: true, ScheduleTime: DateTimeOffset.UtcNow.AddHours(5))), PlatformIds.Xiaohongshu);
        var tw = fixture.Store.CreateVariant(xhs.CreationId, new DraftContent("标题", "正文", [], [asset.Id],
            new PlatformDraftOptions(ScheduleEnabled: false, ScheduleTime: null)), PlatformIds.Twitter);

        var service = fixture.Creations;
        service.ApplySync(xhs.Id, tw.Id, tw.Revision, VariantSyncMode.Overwrite);
        var twAfter = fixture.Store.GetDraft(tw.Id)!;
        Assert.False(twAfter.Content.Options?.ScheduleEnabled ?? false, "小红书定时选项不应复制到 Twitter");

        service.ApplySync(tw.Id, xhs.Id, xhs.Revision, VariantSyncMode.Overwrite);
        var xhsAfter = fixture.Store.GetDraft(xhs.Id)!;
        Assert.True(xhsAfter.Content.Options?.ScheduleEnabled ?? false, "从 Twitter 同步正文时目标小红书应保留自身定时选项");
        File.Delete(path);
    }

    [Fact]
    public void Draft_validator_and_task_runner_pass_options_from_snapshot_into_config()
    {
        using var fixture = new TestStore();
        var adapter = new XiaohongshuAdapter();
        var path = Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".png");
        File.WriteAllBytes(path, [1, 2, 3]);
        var asset = fixture.Store.RegisterAsset(path, "a.png", "image/png", 3);
        var session = fixture.Store.CreateSession("透传校验");
        var when = DateTimeOffset.UtcNow.AddHours(3);
        var draft = fixture.Store.CreateDraft(session.Id, new DraftContent("标题", "正文", [], [asset.Id],
            new PlatformDraftOptions(ScheduleEnabled: true, ScheduleTime: when)), PlatformIds.Xiaohongshu);

        var validator = new DraftValidator(new Dictionary<string, IPlatformAdapter> { ["xiaohongshu"] = adapter });
        Assert.DoesNotContain(validator.Validate("xiaohongshu", draft.Content, [path]), issue => issue.Code == "schedule_time_invalid");

        var badContent = draft.Content with { Options = new PlatformDraftOptions(ScheduleEnabled: true, ScheduleTime: DateTimeOffset.UtcNow.AddMinutes(1)) };
        Assert.Contains(validator.Validate("xiaohongshu", badContent, [path]), issue => issue.Code == "schedule_time_invalid");

        var initial = adapter.InitialState(WithOptions(draft.Content.Options!));
        Assert.True(initial.Data["schedule_enabled"]?.GetValue<bool>());
        Assert.Equal(PlatformScheduleTime.FormatShanghai(when), initial.Data["schedule_display"]?.GetValue<string>());
        File.Delete(path);
    }

    private static PublishDraft WithOptions(PlatformDraftOptions options) => new(
        "d1", "xiaohongshu", 1, 1, "测试标题", "测试正文", ["/tmp/a.png"], [], OptionsConfig(options));

    internal static JsonObject OptionsConfig(PlatformDraftOptions options) => new()
    {
        ["platform_options"] = JsonSerializer.SerializeToNode(options, MokoJson.Options),
    };
}
