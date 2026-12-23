using Moko.Application;
using Moko.Desktop.ViewModels;
using Moko.Infrastructure;
using Moko.Publishing;
using Xunit;

namespace Moko.Tests;

public sealed class ApiKeyMaskDisplayTests
{
    [Fact]
    public void Saved_key_shows_masked_summary_with_last4_and_not_full_key()
    {
        var secrets = new ReadableKeyStore { Key = "sk-ant-api03-supersecret1234" };
        var vm = CreateViewModel(secrets, out _);
        vm.RefreshCommand.Execute(null);

        Assert.True(vm.ShowKeySummary);
        Assert.False(vm.ShowKeyInput);
        Assert.Equal("", vm.ApiKey);
        Assert.Contains("1234", vm.KeySummaryText);
        Assert.Contains("•", vm.KeySummaryText);
        Assert.DoesNotContain("supersecret", vm.KeySummaryText);
        Assert.True(vm.KeySummarySavedBadge);
    }

    [Fact]
    public void Replace_and_cancel_restores_summary_without_touching_stored_key()
    {
        var secrets = new ReadableKeyStore { Key = "sk-old-key-9999" };
        var vm = CreateViewModel(secrets, out _);
        vm.RefreshCommand.Execute(null);

        vm.BeginReplaceKeyCommand.Execute(null);
        Assert.True(vm.ShowKeyInput);
        vm.ApiKey = "sk-typed-but-cancelled";

        vm.CancelReplaceKeyCommand.Execute(null);
        Assert.True(vm.ShowKeySummary);
        Assert.Equal("sk-old-key-9999", secrets.Key);
        Assert.Equal("", vm.ApiKey);
    }

    [Fact]
    public void Replace_save_updates_key_and_returns_to_summary_and_failure_keeps_edit_mode()
    {
        var secrets = new ReadableKeyStore { Key = "sk-old-key-1111" };
        var vm = CreateViewModel(secrets, out var endpointStore);
        vm.RefreshCommand.Execute(null);
        vm.BeginReplaceKeyCommand.Execute(null);
        vm.BaseUrl = "https://api.kimi.com/coding";

        secrets.ThrowOnSave = true;
        vm.ApiKey = "sk-new-key-2222";
        vm.SaveKeyCommand.Execute(null);
        Assert.True(vm.KeyFeedbackIsError);
        Assert.Equal("sk-new-key-2222", vm.ApiKey);
        Assert.Equal("sk-old-key-1111", secrets.Key);
        Assert.True(vm.ShowKeyInput);

        secrets.ThrowOnSave = false;
        vm.SaveKeyCommand.Execute(null);
        Assert.True(vm.KeyFeedbackIsSuccess);
        Assert.Equal("sk-new-key-2222", secrets.Key);
        Assert.True(vm.ShowKeySummary);
        Assert.Contains("2222", vm.KeySummaryText);
        Assert.Equal("https://api.kimi.com/coding", endpointStore.Settings.BaseUrl);
    }

    [Fact]
    public void Saving_endpoint_while_in_summary_mode_does_not_clear_key_and_clear_key_returns_to_input()
    {
        var secrets = new ReadableKeyStore { Key = "sk-keep-me-7777" };
        var vm = CreateViewModel(secrets, out var endpointStore);
        vm.RefreshCommand.Execute(null);

        vm.BaseUrl = "https://api.longcat.chat/anthropic";
        vm.Model = "LongCat-2.5";
        vm.SaveKeyCommand.Execute(null);
        Assert.Equal("sk-keep-me-7777", secrets.Key);
        Assert.True(vm.ShowKeySummary);
        Assert.Equal("LongCat-2.5", endpointStore.Settings.Model);

        vm.ClearKeyCommand.Execute(null);
        Assert.Null(secrets.Key);
        Assert.False(vm.ShowKeySummary);
        Assert.True(vm.ShowKeyInput);
        Assert.Equal("未配置", vm.ModelStatusBadge);
    }

    private static SettingsViewModel CreateViewModel(ReadableKeyStore secrets, out MemoryEndpointStore store)
    {
        store = new MemoryEndpointStore();
        return new SettingsViewModel(secrets, new StubTransport(), new StubInteractions(), endpointStore: store, environment: _ => null);
    }

    private sealed class MemoryEndpointStore : IClaudeEndpointStore
    {
        public ClaudeEndpointSettings Settings { get; private set; } = new();
        public ClaudeEndpointSettings Load() => Settings;
        public void Save(ClaudeEndpointSettings settings) => Settings = settings;
    }

    private sealed class ReadableKeyStore : IApiKeyStore, IReadableApiKeyStore
    {
        public string? Key;
        public bool ThrowOnSave;
        public string? GetApiKey() => Key;
        public bool IsConfigured() => Key is not null;
        public void SaveApiKey(string apiKey)
        {
            if (ThrowOnSave) throw new InvalidOperationException("Keychain 写入失败");
            Key = apiKey;
        }
        public void Clear() => Key = null;
    }

    private sealed class StubTransport : IObservationTransport
    {
        public bool IsConnected => false;
        public Task<Observation> ObserveAsync(ObservationQuery query, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<bool> VerifyTargetAsync(ObservationQuery query, string target, double x, double y, CancellationToken cancellationToken) => throw new NotSupportedException();
    }

    private sealed class StubInteractions : IUserInteractions
    {
        public Task<bool> ConfirmAsync(string title, string message, string confirmLabel) => Task.FromResult(false);
        public Task<IReadOnlyList<string>> PickImagesAsync() => Task.FromResult<IReadOnlyList<string>>([]);
        public Task<IReadOnlyList<string>> PickDocumentsAsync() => Task.FromResult<IReadOnlyList<string>>([]);
    }
}
