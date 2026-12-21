using Moko.Application;
using Moko.Domain;
using Moko.Publishing;
using Moko.Publishing.Xiaohongshu;

namespace Moko.Desktop.Services;

public sealed class BrowserPublishTargetPreflight(IObservationTransport transport, IInputController input) : IPublishTargetPreflight
{
    public async Task<PublishTarget> CheckAsync(CreationDraft draft, CancellationToken cancellationToken)
    {
        if (!transport.IsConnected) throw new PublishConfirmationException("浏览器扩展未连接，请先在设置中检查组件");
        await Task.Run(() =>
        {
            input.ActivateChrome();
            input.OpenUrl(XiaohongshuAdapter.EditorUrl);
        }, cancellationToken);
        await Task.Delay(750, cancellationToken);
        var adapter = new XiaohongshuAdapter();
        var empty = new PublishDraft(draft.Id.ToString(), draft.PlatformId, draft.CreationRevision, draft.Revision, "", "", [], [], []);
        var observation = await transport.ObserveAsync(adapter.ObservationQuery(adapter.InitialState(empty)), cancellationToken);
        var account = XiaohongshuAdapter.ReadAccount(observation) ?? throw new PublishConfirmationException("无法确认小红书登录账号，请在当前 Chrome 登录后重试");
        return new PublishTarget($"default-chrome:{account.AccountId}", account.RedId, account.AccountId);
    }
}
