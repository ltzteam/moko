using System.Net.Sockets;
using Moko.Publishing;

try
{
    var path = Environment.GetEnvironmentVariable("MOKO_NATIVE_SOCKET") ?? NativePaths.DefaultSocketPath();
    using var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
    await socket.ConnectAsync(new UnixDomainSocketEndPoint(path));
    await using var app = new NetworkStream(socket, ownsSocket: true);
    using var input = Console.OpenStandardInput();
    using var output = Console.OpenStandardOutput();
    using var stop = new CancellationTokenSource();
    var appToChrome = NativeFrames.ForwardAsync(app, output, stop.Token);
    var chromeToApp = NativeFrames.ForwardAsync(input, app, stop.Token);
    var completed = await Task.WhenAny(appToChrome, chromeToApp);
    await completed;
    return 0;
}
catch (Exception error)
{
    await Console.Error.WriteLineAsync($"moko native host: {error.Message}");
    return 1;
}
