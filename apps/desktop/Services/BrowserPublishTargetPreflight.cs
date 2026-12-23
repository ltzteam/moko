using Moko.Application;
using Moko.Domain;
using Moko.Publishing;

namespace Moko.Desktop.Services;

public sealed class BrowserPublishTargetPreflight(IObservationTransport transport, IInputController input, PlatformRegistry? platforms = null) : IPublishTargetPreflight
{
    private readonly PlatformRegistry _platforms = platforms ?? PlatformCatalog.Shared;

    public async Task<PublishTarget> CheckAsync(CreationDraft draft, CancellationToken cancellationToken)
    {
        if (!transport.IsConnected) throw new PublishConfirmationException("浏览器扩展未连接，请先在设置中检查组件");
        if (_platforms.Get(draft.PlatformId) is not IPlatformTargetReader reader)
        {
            throw new PublishConfirmationException("该平台不支持浏览器账号核对");
        }

        await Task.Run(() =>
        {
            input.ActivateChrome();
            input.OpenUrl(reader.TargetEntryUrl);
        }, cancellationToken);
        await Task.Delay(750, cancellationToken);

        var adapter = _platforms.Get(draft.PlatformId);
        var empty = new PublishDraft(draft.Id.ToString(), draft.PlatformId, draft.CreationRevision, draft.Revision, "", "", [], [], []);
        var observation = await transport.ObserveAsync(adapter.ObservationQuery(adapter.InitialState(empty)), cancellationToken);
        var account = reader.ReadAccount(observation) ?? throw new PublishConfirmationException($"无法确认 {reader.PlatformLabel} 登录账号，请在当前 Chrome 登录后重试");
        var fingerprint = draft.PlatformId == PlatformIds.Xiaohongshu
            ? $"default-chrome:{account.AccountId}"
            : $"default-chrome:{draft.PlatformId}:{account.AccountId}";
        return new PublishTarget(fingerprint, account.DisplayName, account.AccountId);
    }
}
