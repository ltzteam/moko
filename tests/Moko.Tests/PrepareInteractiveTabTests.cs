using Moko.Publishing;
using Xunit;

namespace Moko.Tests;

public sealed class PrepareInteractiveTabTests
{
    private sealed class RecordingInput : IInputController
    {
        public List<string> Calls { get; } = [];
        public void ActivateChrome() => Calls.Add("ActivateChrome");
        public void EnsureChromeFrontmost() { }
        public void EnsureChromeTabActive(ulong tabId) => Calls.Add($"EnsureChromeTabActive:{tabId}");
        public void ActivateChromeTab(ulong tabId) => Calls.Add($"ActivateChromeTab:{tabId}");
        public void OpenUrl(string url) => Calls.Add($"OpenUrl:{url}");
        public void MoveTo(ScreenPoint point) { }
        public void Click(ScreenPoint point) { }
        public void ClickCurrent() { }
        public void TypeText(string text) { }
        public void KeyPress(string key) { }
        public void SelectAll() { }
        public void PasteText(string text) { }
        public void RestoreClipboardAfterPaste() { }
        public void Scroll(int deltaY) { }
        public void SelectFiles(IReadOnlyList<string> paths) { }
    }

    [Fact]
    public async Task Prepare_activates_chrome_then_target_tab_without_opening_urls()
    {
        var input = new RecordingInput();
        var transport = new NullTransport();
        var executor = new BrowserExecutor(transport, input);
        await executor.PrepareInteractiveTabAsync(12345UL, CancellationToken.None);
        Assert.Equal(new[] { "ActivateChrome", "ActivateChromeTab:12345" }, input.Calls);

        input.Calls.Clear();
        await executor.PrepareInteractiveTabAsync(null, CancellationToken.None);
        Assert.Equal(new[] { "ActivateChrome" }, input.Calls);
    }

    private sealed class NullTransport : IObservationTransport
    {
        public bool IsConnected => true;
        public Task<Observation> ObserveAsync(ObservationQuery query, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<bool> VerifyTargetAsync(ObservationQuery query, string target, double x, double y, CancellationToken cancellationToken) => throw new NotSupportedException();
    }
}
