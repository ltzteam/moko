using Moko.Application;
using Moko.Domain;
using Moko.Infrastructure;

namespace Moko.Tests;

internal sealed class TestStore : IDisposable
{
    private readonly string _directory;
    public TestStore()
    {
        _directory = Path.Combine(Path.GetTempPath(), "moko-tests-" + Guid.NewGuid());
        Directory.CreateDirectory(_directory);
        DatabasePath = Path.Combine(_directory, "moko.sqlite3");
        Store = new SqliteMokoStore(DatabasePath);
        Assets = new LocalAssetStorage(Store, Path.Combine(_directory, "assets"));
        Creations = new CreationService(Store, Assets);
    }

    public string DatabasePath { get; }
    public IMokoStore Store { get; }
    public LocalAssetStorage Assets { get; }
    public CreationService Creations { get; }

    public IMokoStore Reopen() => new SqliteMokoStore(DatabasePath);

    public void Dispose()
    {
        try { Directory.Delete(_directory, true); } catch { }
    }
}

internal sealed class FakeChatModel(params IReadOnlyList<ChatModelEvent>[] rounds) : IChatModel
{
    private int _round;
    public List<ChatModelRequest> Requests { get; } = [];
    public IReadOnlyList<ChatModelEvent>[] Rounds { get; set; } = rounds;

    public async IAsyncEnumerable<ChatModelEvent> StreamAsync(ChatModelRequest request, [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken)
    {
        Requests.Add(request);
        var round = _round < Rounds.Length ? Rounds[_round++] : [new TextDelta("完成")];
        foreach (var item in round)
        {
            cancellationToken.ThrowIfCancellationRequested();
            yield return item;
            await Task.Yield();
        }
    }
}

internal static class TestData
{
    public static DraftContent Content(string title = "测试标题", string body = "测试正文") => new(title, body, ["共创"], []);
}
