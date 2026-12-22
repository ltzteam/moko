using Avalonia.Controls;
using Avalonia.Markup.Xaml;
using Avalonia.Styling;

namespace Moko.Desktop.Services;

public static class ThemeResources
{
    public static void Register(IResourceDictionary resources)
    {
        var uri = new System.Uri("avares://Moko.Desktop/Styles/ThemeTokens.axaml");
        if (AvaloniaXamlLoader.Load(uri) is ResourceDictionary dictionary)
            resources.MergedDictionaries.Add(dictionary);
    }
}
