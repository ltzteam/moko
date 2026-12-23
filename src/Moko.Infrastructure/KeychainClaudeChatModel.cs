using System.Runtime.CompilerServices;
using Moko.Application;

namespace Moko.Infrastructure;

public sealed class KeychainClaudeChatModel(
    KeychainSecretStore secrets,
    HttpClient http,
    IClaudeEndpointStore? endpointStore = null,
    Func<string, string?>? environment = null) : IChatModel
{
    private readonly IClaudeEndpointStore _endpointStore = endpointStore ?? new ClaudeEndpointStore();
    private readonly Func<string, string?> _environment = environment ?? Environment.GetEnvironmentVariable;

    public async IAsyncEnumerable<ChatModelEvent> StreamAsync(ChatModelRequest request, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        var model = new ClaudeChatModel(http, () =>
            ClaudeEndpointOptions.Resolve(_endpointStore.Load(), _environment, secrets.GetApiKey()));
        await foreach (var item in model.StreamAsync(request, cancellationToken).ConfigureAwait(false)) yield return item;
    }
}
