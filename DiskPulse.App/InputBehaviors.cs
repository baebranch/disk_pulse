using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;

namespace DiskPulse.App;

/// <summary>
/// Attached options for the app-wide TextBox template in App.xaml, so every field shares one look and layout:
/// <list type="bullet">
/// <item><see cref="PlaceholderProperty"/>: hint text shown while the box is empty.</item>
/// <item><see cref="IsSearchProperty"/>: shows a search icon at the start of the box.</item>
/// <item><see cref="DigitsOnlyProperty"/>: accepts only the digits 0-9, whether typed or pasted.</item>
/// </list>
/// </summary>
public static class InputBehaviors
{
    public static readonly DependencyProperty PlaceholderProperty = DependencyProperty.RegisterAttached(
        "Placeholder", typeof(string), typeof(InputBehaviors), new PropertyMetadata(string.Empty));

    public static string GetPlaceholder(DependencyObject element) => (string)element.GetValue(PlaceholderProperty);
    public static void SetPlaceholder(DependencyObject element, string value) => element.SetValue(PlaceholderProperty, value);

    public static readonly DependencyProperty IsSearchProperty = DependencyProperty.RegisterAttached(
        "IsSearch", typeof(bool), typeof(InputBehaviors), new PropertyMetadata(false));

    public static bool GetIsSearch(DependencyObject element) => (bool)element.GetValue(IsSearchProperty);
    public static void SetIsSearch(DependencyObject element, bool value) => element.SetValue(IsSearchProperty, value);

    public static readonly DependencyProperty DigitsOnlyProperty = DependencyProperty.RegisterAttached(
        "DigitsOnly", typeof(bool), typeof(InputBehaviors), new PropertyMetadata(false, OnDigitsOnlyChanged));

    public static bool GetDigitsOnly(DependencyObject element) => (bool)element.GetValue(DigitsOnlyProperty);
    public static void SetDigitsOnly(DependencyObject element, bool value) => element.SetValue(DigitsOnlyProperty, value);

    private static void OnDigitsOnlyChanged(DependencyObject element, DependencyPropertyChangedEventArgs e)
    {
        if (element is not TextBox box) return;
        if ((bool)e.NewValue)
        {
            box.PreviewTextInput += RejectNonDigitInput;
            box.PreviewKeyDown += RejectSpace;
            DataObject.AddPastingHandler(box, RejectNonDigitPaste);
            InputMethod.SetIsInputMethodEnabled(box, false); // no IME composition of non-digit characters
        }
        else
        {
            box.PreviewTextInput -= RejectNonDigitInput;
            box.PreviewKeyDown -= RejectSpace;
            DataObject.RemovePastingHandler(box, RejectNonDigitPaste);
            InputMethod.SetIsInputMethodEnabled(box, true);
        }
    }

    private static bool IsDigits(string text) => text.Length > 0 && text.All(c => c is >= '0' and <= '9');

    private static void RejectNonDigitInput(object sender, TextCompositionEventArgs e)
    {
        if (!IsDigits(e.Text)) e.Handled = true;
    }

    // Space is delivered as a key, not as text input, so it bypasses PreviewTextInput.
    private static void RejectSpace(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Space) e.Handled = true;
    }

    private static void RejectNonDigitPaste(object sender, DataObjectPastingEventArgs e)
    {
        if (e.DataObject.GetData(DataFormats.UnicodeText) is not string text || !IsDigits(text.Trim()))
            e.CancelCommand();
    }
}
