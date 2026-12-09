using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;

namespace DiskPulse.App.Tests;

public sealed class TextBoxTemplateTests
{
    /// <summary>Regression: a fixed-height field clipped the bottom of its text. The text area must be at least as
    /// tall as the text, both at the template's own minimum height and at the 32 px the fields used to force.</summary>
    [Theory]
    [InlineData(double.NaN)]
    [InlineData(32)]
    public void SingleLineTextIsNotClipped(double height)
    {
        WpfTest.Run(() =>
        {
            var box = new TextBox { Text = "Filter gjpqy", Width = 220, Height = height };
            InputBehaviors.SetIsSearch(box, true);
            InputBehaviors.SetPlaceholder(box, "Filter locations");
            Layout(box);

            var host = Assert.IsType<ScrollViewer>(box.Template.FindName("PART_ContentHost", box));
            Assert.True(host.ExtentHeight > 0, "The text was not laid out.");
            Assert.True(host.ViewportHeight + 0.5 >= host.ExtentHeight,
                $"Text is clipped: {host.ExtentHeight:F1} px of text in a {host.ViewportHeight:F1} px area.");
            Assert.True(box.ActualHeight >= 32);
        });
    }

    [Fact]
    public void SearchIconAndPlaceholderFollowTheAttachedOptions()
    {
        WpfTest.Run(() =>
        {
            var box = new TextBox();
            InputBehaviors.SetIsSearch(box, true);
            InputBehaviors.SetPlaceholder(box, "Filter locations");
            Layout(box);

            var glyph = Assert.IsType<TextBlock>(box.Template.FindName("SearchGlyph", box));
            var placeholder = Assert.IsType<TextBlock>(box.Template.FindName("PlaceholderText", box));
            Assert.Equal(Visibility.Visible, glyph.Visibility);
            Assert.Equal(Visibility.Visible, placeholder.Visibility);
            Assert.Equal("Filter locations", placeholder.Text);

            box.Text = "C:";
            box.UpdateLayout();
            Assert.Equal(Visibility.Collapsed, placeholder.Visibility);
        });
    }

    [Fact]
    public void DigitsOnlyRejectsLettersSpacesAndNonNumericPastes()
    {
        WpfTest.Run(() =>
        {
            var box = new TextBox();
            InputBehaviors.SetDigitsOnly(box, true);
            Layout(box);

            Assert.False(TypeText(box, "7"), "A digit must be accepted.");
            Assert.True(TypeText(box, "a"), "A letter must be rejected.");
            Assert.True(TypeText(box, "-"), "A sign must be rejected.");

            Assert.False(Paste(box, "365"), "A numeric paste must be accepted.");
            Assert.True(Paste(box, "30 days"), "A non-numeric paste must be rejected.");
        });
    }

    /// <summary>The row remove button loads, uses the quiet style, and its icon name is valid (an invalid icon name
    /// would only fail at runtime when a folder row is first shown).</summary>
    [Fact]
    public void RowRemoveButtonAndDismissIconLoad()
    {
        WpfTest.Run(() =>
        {
            var view = new DuplicateView();
            var style = Assert.IsType<Style>(view.FindResource("RowRemoveButton"));
            var button = new Button { Style = style };
            button.Content = System.Windows.Markup.XamlReader.Parse(
                "<fluent:FluentIcon xmlns:fluent=\"clr-namespace:FluentIcons.Wpf;assembly=FluentIcons.Wpf\" Icon=\"Dismiss\" IconSize=\"Size16\"/>");
            Layout(button);

            Assert.Equal(24, button.ActualWidth);
            Assert.Equal(0.6, button.Opacity, 3); // muted until its row is hovered
        });
    }

    private static void Layout(FrameworkElement element)
    {
        // A control created in code only picks up its implicit (app-wide) style once it is initialized,
        // which XAML does through BeginInit/EndInit.
        if (!element.IsInitialized)
        {
            element.BeginInit();
            element.EndInit();
        }
        element.ApplyTemplate();
        element.Measure(new Size(600, 200));
        element.Arrange(new Rect(element.DesiredSize));
        element.UpdateLayout();
    }

    /// <summary>Raises the same preview event as typing; returns true when the input was blocked.</summary>
    private static bool TypeText(TextBox box, string text)
    {
        var args = new TextCompositionEventArgs(Keyboard.PrimaryDevice, new TextComposition(InputManager.Current, box, text))
        {
            RoutedEvent = UIElement.PreviewTextInputEvent
        };
        box.RaiseEvent(args);
        return args.Handled;
    }

    /// <summary>Raises the paste check; returns true when the paste was cancelled.</summary>
    private static bool Paste(TextBox box, string text)
    {
        var args = new DataObjectPastingEventArgs(new DataObject(DataFormats.UnicodeText, text), false, DataFormats.UnicodeText);
        box.RaiseEvent(args);
        return args.CommandCancelled;
    }
}
