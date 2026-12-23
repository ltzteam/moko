using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Moko.Application;
using Moko.Domain;
using Moko.Desktop.ViewModels;
using Moko.Desktop.Views;
using Moko.Infrastructure;
using Moko.Publishing;
using Xunit;

namespace Moko.Tests;

public sealed class TextBoxVisualTests
{
    [AvaloniaFact]
    public void Composer_has_no_inner_border_frame_and_watermark_matches_text_origin()
    {
        using var fixture = new TestStore();
        var ws = CreateWorkspace(fixture);
        var window = ShowConversation(fixture, ws);

        var box = window.GetVisualDescendants().OfType<TextBox>().First(t => t.Name == "ComposerBox");
        var innerBorder = box.GetVisualChildren().OfType<Border>().First();
        Assert.True(innerBorder is null || innerBorder.BorderThickness == default || innerBorder.BorderThickness.Top == 0,
$"innerBorder th={innerBorder?.BorderThickness} name={innerBorder?.Name} count={box.GetVisualDescendants().OfType<Border>().Count()} parents={string.Join(">", innerBorder!.GetVisualAncestors().Take(5).Select(a => (a as Control)?.Name ?? a.GetType().Name))}");

        var wm = box.GetVisualDescendants().OfType<TextBlock>().First(t => t.Name == "PART_Watermark");
        var tp = box.GetVisualDescendants().OfType<TextPresenter>().First(t => t.Name == "PART_TextPresenter");
        Assert.True(wm.IsEffectivelyVisible);
        Assert.Equal(box.Padding.Left, box.Padding.Top, precision: 0);

        var wmOrigin = wm.TranslatePoint(new Point(0, 0), box)!.Value;
        var tpOrigin = tp.TranslatePoint(new Point(0, 0), box)!.Value;
        Assert.True(Math.Abs(wmOrigin.X - tpOrigin.X) < 0.5 && Math.Abs(wmOrigin.Y - tpOrigin.Y) < 0.5,
            $"水印({wmOrigin})与文本输入({tpOrigin})起点必须一致");
        Assert.Equal(wm.FontSize, tp.FontSize);

        ws.Composer = "测试输入";
        Dispatcher.UIThread.RunJobs();
        Assert.False(wm.IsEffectivelyVisible);

        ws.Composer = "";
        Dispatcher.UIThread.RunJobs();
        Assert.True(wm.IsEffectivelyVisible);
        window.Close();
    }

    [AvaloniaFact]
    public void Focused_textbox_and_composer_card_use_soft_neutral_border_not_blue_or_accent()
    {
        using var fixture = new TestStore();
        var ws = CreateWorkspace(fixture);
        var window = ShowConversation(fixture, ws);
        window.Activate();
        var box = window.GetVisualDescendants().OfType<TextBox>().First(t => t.Name == "ComposerBox");
        box.Focus();
        Dispatcher.UIThread.RunJobs();
        window.UpdateLayout();

        Assert.True(Avalonia.Application.Current!.TryGetResource("BorderHoverBrush", window.ActualThemeVariant, out var hbObj));
        var hoverBrush = (ISolidColorBrush)hbObj!;
        var card = box.GetVisualAncestors().OfType<Border>().First(b => b.Classes.Contains("composer"));
        Assert.Equal(hoverBrush.Color.ToString(), (card.BorderBrush as ISolidColorBrush)?.Color.ToString() ?? card.BorderBrush?.ToString() ?? "null");

        var standalone = new TextBox { Width = 260 };
        var host = new Window { Content = standalone, Width = 320, Height = 120 };
        host.Show();
        host.Activate();
        standalone.Focus();
        Dispatcher.UIThread.RunJobs();
        Assert.Equal(hoverBrush.Color, ((ISolidColorBrush)standalone.BorderBrush!).Color);
        Assert.Equal(new Thickness(1), standalone.BorderThickness);
        var sb = standalone.GetVisualChildren().OfType<Border>().First();
        Assert.Equal(hoverBrush.Color, ((ISolidColorBrush)sb.BorderBrush!).Color);
        Assert.Equal(new Thickness(1), sb.BorderThickness);
        host.Close();
        window.Close();
    }

    [AvaloniaFact]
    public void Password_masking_and_reveal_still_work_with_new_template()
    {
        var input = new TextBox { Text = "secret-value-123", PasswordChar = '•', Width = 300 };
        var window = new Window { Content = input };
        window.Show();
        Dispatcher.UIThread.RunJobs();
        var tp = input.GetVisualDescendants().OfType<TextPresenter>().First();
        Assert.Equal('•', tp.PasswordChar);
        Assert.Equal("secret-value-123", tp.Text);

        input.PasswordChar = '\0';
        Dispatcher.UIThread.RunJobs();
        Assert.Equal('\0', tp.PasswordChar);
        window.Close();
    }

    [AvaloniaFact]
    public void Clicking_composer_card_padding_focuses_input_without_origin_shift()
    {
        using var fixture = new TestStore();
        var ws = CreateWorkspace(fixture);
        var window = ShowConversation(fixture, ws);
        window.Activate();
        var box = window.GetVisualDescendants().OfType<TextBox>().First(t => t.Name == "ComposerBox");
        var card = box.GetVisualAncestors().OfType<Border>().First(b => b.Classes.Contains("composer"));
        // 先让其他位置失去输入框焦点
        var other = new TextBox();
        var host = new Window { Content = other };
        host.Show();
        other.Focus();
        Dispatcher.UIThread.RunJobs();
        Assert.False(box.IsFocused);

        var cardTopLeft = card.TranslatePoint(new Point(0, 0), window)!.Value;
        var pt = cardTopLeft + new Point(22, 4); // 卡片顶部 10px 内边距内（BorderThickness=1）
        window.MouseDown(pt, Avalonia.Input.MouseButton.Left);
        window.MouseUp(pt, Avalonia.Input.MouseButton.Left);
        Dispatcher.UIThread.RunJobs();

        Assert.True(box.IsFocused, "点击 composer 卡片内边距空白处应聚焦输入框");
        window.Close();
    }

    [AvaloniaFact]
    public void SelectAll_propagates_selection_range_to_text_presenter()
    {
        var input = new TextBox { Text = "hello world", Width = 280 };
        var window = new Window { Content = input };
        window.Show();
        Dispatcher.UIThread.RunJobs();

        input.SelectAll();
        Dispatcher.UIThread.RunJobs();

        var tp = input.GetVisualDescendants().OfType<TextPresenter>().First();
        Assert.Equal(0, tp.SelectionStart);
        Assert.Equal("hello world".Length, tp.SelectionEnd);
        Assert.True(tp.ShowSelectionHighlight);
        window.Close();
    }

    private static CreativeWorkspaceViewModel CreateWorkspace(TestStore fixture) =>
        new(fixture.Store, fixture.Creations, fixture.Assets,
            new CreativeAgent(fixture.Store, fixture.Creations, new FakeChatModel(), CreativeSkill.Load()),
            new PublishService(fixture.Store, new StubRunner()), new FakeInteractions());

    private static Window ShowConversation(TestStore fixture, CreativeWorkspaceViewModel ws)
    {
        var window = new Window { Content = new ConversationView { DataContext = ws }, Width = 900, Height = 700 };
        window.Show();
        Dispatcher.UIThread.RunJobs();
        window.UpdateLayout();
        return window;
    }

    private sealed class StubRunner : IPublishTaskRunner
    {
        public Task<PublishTaskResult> ExecuteAsync(PublishTask task, CancellationToken cancellationToken) => throw new NotSupportedException();
    }
}
