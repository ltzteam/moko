using System.Text.RegularExpressions;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Markup.Xaml.MarkupExtensions;
using Avalonia.Media;
using Avalonia.Media.TextFormatting;

namespace Moko.Desktop.Views;

public sealed partial class MarkdownView : ContentControl
{
    public static readonly StyledProperty<string> TextProperty = AvaloniaProperty.Register<MarkdownView, string>(nameof(Text), "");
    public static readonly StyledProperty<bool> IsStreamingProperty = AvaloniaProperty.Register<MarkdownView, bool>(nameof(IsStreaming), false);
    private TextBlock? _streamingBlock;

    public string Text
    {
        get => GetValue(TextProperty);
        set => SetValue(TextProperty, value);
    }

    public MarkdownView()
    {
        Rebuild("");
    }

    public bool IsStreaming
    {
        get => GetValue(IsStreamingProperty);
        set => SetValue(IsStreamingProperty, value);
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == IsStreamingProperty && change.NewValue is false)
            _streamingBlock = null;
        if (change.Property == TextProperty || change.Property == IsStreamingProperty)
        {
            if (IsStreaming) RenderStreamingText();
            else Rebuild(Text ?? "");
        }
    }

    private void RenderStreamingText()
    {
        // 流式阶段只更新单个 TextBlock.Text，不随每个 token 销毁重建整棵 Markdown 视觉树；完成后一次性渲染完整 Markdown
        if (_streamingBlock is null)
        {
            _streamingBlock = new TextBlock
            {
                FontSize = 15,
                LineHeight = 24,
                TextWrapping = TextWrapping.Wrap,
            };
        }
        _streamingBlock.Text = Text ?? "";
        if (!ReferenceEquals(Content, _streamingBlock)) Content = _streamingBlock;
    }

    private void Rebuild(string markdown)
    {
        var root = new StackPanel { Spacing = 10 };
        var lines = (markdown ?? "").Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n');
        var paragraph = new List<string>();

        void FlushParagraph()
        {
            if (paragraph.Count == 0) return;
            var text = string.Join("\n", paragraph);
            paragraph.Clear();
            root.Children.Add(CreateParagraph(text, 15, FontWeight.Normal));
        }

        for (var i = 0; i < lines.Length; i++)
        {
            var line = lines[i];
            if (line.TrimStart().StartsWith("```", StringComparison.Ordinal))
            {
                FlushParagraph();
                var language = line.Trim().TrimStart('`').Trim();
                var code = new List<string>();
                i++;
                while (i < lines.Length && !lines[i].TrimStart().StartsWith("```", StringComparison.Ordinal))
                {
                    code.Add(lines[i]);
                    i++;
                }
                root.Children.Add(CreateCodeBlock(string.Join("\n", code), language));
                continue;
            }

            var trimmed = line.TrimStart();
            if (trimmed.Length == 0)
            {
                FlushParagraph();
                continue;
            }

            if (trimmed.StartsWith('#'))
            {
                var level = 0;
                while (level < trimmed.Length && trimmed[level] == '#') level++;
                if (level <= 4 && level < trimmed.Length && trimmed[level] == ' ')
                {
                    FlushParagraph();
                    root.Children.Add(CreateParagraph(trimmed[(level + 1)..].Trim(), level == 1 ? 20 : level == 2 ? 18 : 16, FontWeight.SemiBold));
                    continue;
                }
            }

            if (trimmed.StartsWith("- ", StringComparison.Ordinal) || trimmed.StartsWith("* ", StringComparison.Ordinal))
            {
                FlushParagraph();
                var item = CreateParagraph("•  " + trimmed[2..].TrimStart(), 15, FontWeight.Normal);
                item.Margin = new Thickness(6, 0, 0, 0);
                root.Children.Add(item);
                continue;
            }

            if (Regex.IsMatch(trimmed, @"^\d+\.\s+"))
            {
                FlushParagraph();
                root.Children.Add(CreateParagraph(trimmed, 15, FontWeight.Normal));
                continue;
            }

            paragraph.Add(line);
        }
        FlushParagraph();
        Content = root;
    }

    private static TextBlock CreateParagraph(string text, double fontSize, FontWeight weight)
    {
        var block = new TextBlock
        {
            FontSize = fontSize,
            FontWeight = weight,
            LineHeight = 24,
            TextWrapping = TextWrapping.Wrap,
        };
        AppendInlines(block, text);
        return block;
    }

    private static void AppendInlines(TextBlock block, string text)
    {
        var inlines = block.Inlines ??= new Avalonia.Controls.Documents.InlineCollection();
        var matches = InlineTokenRegex().Matches(text);
        var lastIndex = 0;
        foreach (Match match in matches)
        {
            if (match.Index > lastIndex) inlines.Add(new Avalonia.Controls.Documents.Run(text[lastIndex..match.Index]));
            var token = match.Value;
            if (token.StartsWith("**", StringComparison.Ordinal))
            {
                inlines.Add(new Avalonia.Controls.Documents.Run(token[2..^2]) { FontWeight = FontWeight.Bold });
            }
            else if (token.StartsWith('`'))
            {
                var inlineCode = new Avalonia.Controls.Documents.Run(token[1..^1])
                {
                    FontFamily = new FontFamily("Menlo, SFMono-Regular, monospace"),
                    FontSize = 13,
                };
                inlineCode.Bind(Avalonia.Controls.Documents.TextElement.BackgroundProperty, new DynamicResourceExtension("InlineCodeBrush"));
                inlines.Add(inlineCode);
            }
            else
            {
                var closeBracket = token.IndexOf("](", StringComparison.Ordinal);
                var label = token[1..closeBracket];
                var url = token[(closeBracket + 2)..^1];
                var run = new Avalonia.Controls.Documents.Run(label) { TextDecorations = TextDecorations.Underline };
                inlines.Add(run);
                inlines.Add(new Avalonia.Controls.Documents.Run($"（{url}）") { FontSize = 12 });
            }
            lastIndex = match.Index + token.Length;
        }
        if (lastIndex < text.Length) inlines.Add(new Avalonia.Controls.Documents.Run(text[lastIndex..]));
    }

    private Control CreateCodeBlock(string code, string language)
    {
        var copy = new Button
        {
            Content = "复制",
            FontSize = 11,
            Padding = new Thickness(8, 2),
            HorizontalAlignment = HorizontalAlignment.Right,
        };
        copy.Click += async (_, _) =>
        {
            if (TopLevel.GetTopLevel(this)?.Clipboard is { } clipboard) await clipboard.SetTextAsync(code);
        };
        var header = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), Margin = new Thickness(0, 0, 0, 6) };
        header.Children.Add(new TextBlock { Text = string.IsNullOrWhiteSpace(language) ? "代码" : language, FontSize = 11, Opacity = 0.7 });
        Grid.SetColumn(copy, 1);
        header.Children.Add(copy);
        var body = new TextBlock
        {
            Text = code,
            FontFamily = new FontFamily("Menlo, SFMono-Regular, monospace"),
            FontSize = 12,
            LineHeight = 19,
            TextWrapping = TextWrapping.Wrap,
        };
        var stack = new StackPanel { Spacing = 4 };
        stack.Children.Add(header);
        stack.Children.Add(body);
        var border = new Border
        {
            Padding = new Thickness(12, 8),
            CornerRadius = new CornerRadius(8),
            BorderThickness = new Thickness(1),
            Child = stack,
        };
        border.Bind(Border.BackgroundProperty, new DynamicResourceExtension("CodeSurfaceBrush"));
        border.Bind(Border.BorderBrushProperty, new DynamicResourceExtension("LineBrush"));
        return border;
    }

    [GeneratedRegex(@"\*\*[^*]+\*\*|`[^`\n]+`|\[[^\]\n]+\]\([^\)\s]+\)", RegexOptions.Compiled)]
    private static partial Regex InlineTokenRegex();
}
