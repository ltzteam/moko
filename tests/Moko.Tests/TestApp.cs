using Avalonia;
using Avalonia.Headless;
using Avalonia.Markup.Xaml.Styling;
using Avalonia.Themes.Fluent;

[assembly: AvaloniaTestApplication(typeof(Moko.Tests.TestAppBuilder))]

namespace Moko.Tests;

public sealed class TestApp : Avalonia.Application
{
    public override void Initialize()
    {
        RequestedThemeVariant = Avalonia.Styling.ThemeVariant.Light;
        Moko.Desktop.Services.ThemeResources.Register(Resources);
        Styles.Add(new FluentTheme());
        Styles.Add(new StyleInclude(new Uri("avares://Moko.Desktop/Styles/Theme.axaml"))
        {
            Source = new Uri("avares://Moko.Desktop/Styles/Theme.axaml"),
        });
    }
}

public static class TestAppBuilder
{
    public static AppBuilder BuildAvaloniaApp() => AppBuilder.Configure<TestApp>()
        .UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = true });
}
