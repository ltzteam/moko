using Moko.Application;
using Moko.Domain;
using Moko.Publishing;

namespace Moko.Desktop.Services;

public sealed class BrowserPublishTargetPreflight(
    IObservationTransport transport,
    IInputController input,
    PlatformRegistry? platforms = null,
    TimeSpan? readyTimeout = null,
    TimeSpan? pollInterval = null) : IPublishTargetPreflight
{
    private readonly PlatformRegistry _platforms = platforms ?? PlatformCatalog.Shared;
    private readonly TimeSpan _readyTimeout = readyTimeout ?? TimeSpan.FromSeconds(12);
    private readonly TimeSpan _pollInterval = pollInterval ?? TimeSpan.FromMilliseconds(250);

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

        var adapter = _platforms.Get(draft.PlatformId);
        var empty = new PublishDraft(draft.Id.ToString(), draft.PlatformId, draft.CreationRevision, draft.Revision, "", "", [], [], []);
        var deadline = DateTimeOffset.UtcNow + _readyTimeout;
        string? lastError = null;

        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                var observation = await transport.ObserveAsync(adapter.ObservationQuery(adapter.InitialState(empty)), cancellationToken).ConfigureAwait(false);
                if (IsExpectedPageUrl(draft.PlatformId, observation.Url))
                {
                    var account = reader.ReadAccount(observation);
                    if (account is not null && !string.IsNullOrWhiteSpace(account.AccountId))
                    {
                        var fingerprint = draft.PlatformId == PlatformIds.Xiaohongshu
                            ? $"default-chrome:{account.AccountId}"
                            : $"default-chrome:{draft.PlatformId}:{account.AccountId}";
                        return new PublishTarget(fingerprint, account.DisplayName, account.AccountId);
                    }
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception error)
            {
                lastError = error.Message;
            }

            if (DateTimeOffset.UtcNow >= deadline)
            {
                var suffix = lastError is not null ? $"（最近观察错误：{lastError}）" : "";
                throw new PublishConfirmationException($"核对{reader.PlatformLabel}账号超时（{_readyTimeout.TotalSeconds:F0} 秒内未读取到目标页面的已登录账号）{suffix}。请确认 Chrome 已打开平台页面并已登录后重试");
            }
            await Task.Delay(_pollInterval, cancellationToken).ConfigureAwait(false);
        }
    }

    private static bool IsExpectedPageUrl(string platformId, string url)
    {
        if (string.IsNullOrWhiteSpace(url)) return false;
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri)) return false;
        var host = uri.Host.ToLowerInvariant();
        return platformId switch
        {
            PlatformIds.Xiaohongshu => host.EndsWith("xiaohongshu.com", StringComparison.Ordinal),
            PlatformIds.Twitter => host == "x.com" || host.EndsWith(".x.com", StringComparison.Ordinal) || host == "twitter.com" || host.EndsWith(".twitter.com", StringComparison.Ordinal),
            _ => true,
        };
    }
}
