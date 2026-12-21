using System.Runtime.CompilerServices;
using Moko.Application;

namespace Moko.Infrastructure;

public sealed class KeychainClaudeChatModel(KeychainSecretStore secrets, HttpClient http) : IChatModel
{
    public async IAsyncEnumerable<ChatModelEvent> StreamAsync(ChatModelRequest request, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        var key = secrets.GetApiKey() ?? throw new InvalidOperationException("请先在设置中配置 Claude API Key");
        var model = new ClaudeChatModel(http, key);
        await foreach (var item in model.StreamAsync(request, cancellationToken).ConfigureAwait(false)) yield return item;
    }
}
