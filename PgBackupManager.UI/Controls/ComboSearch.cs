using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using PgBackupManager.UI.Services;

namespace PgBackupManager.UI.Controls;

/// <summary>Adds a search box to the dropdown of any ComboBox using the InputCombo style:
/// ctrl:ComboSearch.IsEnabled="True".
/// Rows are hidden rather than filtered out of Items, because a ComboBox drops its
/// SelectedItem (and clears whatever is bound to it) as soon as a filter excludes it.</summary>
public static class ComboSearch
{
    public static readonly DependencyProperty IsEnabledProperty = DependencyProperty.RegisterAttached(
        "IsEnabled", typeof(bool), typeof(ComboSearch), new PropertyMetadata(false, OnIsEnabledChanged));
    public static bool GetIsEnabled(DependencyObject o) => (bool)o.GetValue(IsEnabledProperty);
    public static void SetIsEnabled(DependencyObject o, bool value) => o.SetValue(IsEnabledProperty, value);

    // Read by the InputCombo template to show "No matches".
    public static readonly DependencyProperty HasNoMatchesProperty = DependencyProperty.RegisterAttached(
        "HasNoMatches", typeof(bool), typeof(ComboSearch), new PropertyMetadata(false));
    public static bool GetHasNoMatches(DependencyObject o) => (bool)o.GetValue(HasNoMatchesProperty);
    public static void SetHasNoMatches(DependencyObject o, bool value) => o.SetValue(HasNoMatchesProperty, value);

    private static void OnIsEnabledChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not ComboBox combo) return;
        combo.DropDownOpened -= OnOpened;
        combo.PreviewKeyDown -= OnPreviewKeyDown;
        combo.PreviewTextInput -= OnPreviewTextInput;
        if (!(bool)e.NewValue) return;
        combo.DropDownOpened += OnOpened;
        combo.PreviewKeyDown += OnPreviewKeyDown;
        combo.PreviewTextInput += OnPreviewTextInput;
    }

    private static TextBox? SearchBox(ComboBox combo) => combo.Template?.FindName("PART_Search", combo) as TextBox;

    private static void OnOpened(object? sender, System.EventArgs e)
    {
        var combo = (ComboBox)sender!;
        if (SearchBox(combo) is not { } box) return;
        box.TextChanged -= OnSearchChanged;
        box.Clear();
        box.TextChanged += OnSearchChanged;
        Apply(combo, "");
        // The ComboBox focuses its selected row while opening; take focus after that.
        combo.Dispatcher.BeginInvoke(DispatcherPriority.Input, () => { if (combo.IsDropDownOpen) box.Focus(); });
    }

    private static void OnSearchChanged(object sender, TextChangedEventArgs e)
    {
        var box = (TextBox)sender;
        if (box.TemplatedParent is ComboBox combo) Apply(combo, box.Text);
    }

    private static void Apply(ComboBox combo, string query)
    {
        var any = query.Length == 0;
        for (var i = 0; i < combo.Items.Count; i++)
        {
            var match = SearchText.Matches(combo.Items[i]?.ToString() ?? "", query);
            any |= match;
            if (combo.ItemContainerGenerator.ContainerFromIndex(i) is UIElement row)
                row.Visibility = match ? Visibility.Visible : Visibility.Collapsed;
        }
        SetHasNoMatches(combo, !any);
    }

    private static ComboBoxItem? FirstMatch(ComboBox combo) =>
        Enumerable.Range(0, combo.Items.Count)
            .Select(i => combo.ItemContainerGenerator.ContainerFromIndex(i) as ComboBoxItem)
            .FirstOrDefault(row => row?.Visibility == Visibility.Visible);

    private static void OnPreviewKeyDown(object sender, KeyEventArgs e)
    {
        var combo = (ComboBox)sender;
        if (!combo.IsDropDownOpen || SearchBox(combo) is not { } box) return;

        if (box.IsKeyboardFocused && e.Key == Key.Enter)
        {
            if (box.Text.Length > 0 && FirstMatch(combo) is { } row) combo.SelectedItem = combo.ItemContainerGenerator.ItemFromContainer(row);
            if (box.Text.Length == 0 || !GetHasNoMatches(combo)) combo.IsDropDownOpen = false;
            e.Handled = true;
        }
        else if (box.IsKeyboardFocused && e.Key == Key.Down)
        {
            FirstMatch(combo)?.Focus();
            e.Handled = true;
        }
        else if (e.Key == Key.Back && e.OriginalSource is not TextBox)
        {
            if (box.Text.Length > 0) box.Text = box.Text[..^1];
            FocusAtEnd(box);
            e.Handled = true;
        }
    }

    // Moving the mouse over a row gives that row the focus; keep typing going to the search box.
    private static void OnPreviewTextInput(object sender, TextCompositionEventArgs e)
    {
        var combo = (ComboBox)sender;
        if (!combo.IsDropDownOpen || e.OriginalSource is TextBox || string.IsNullOrEmpty(e.Text) || char.IsControl(e.Text[0])) return;
        if (SearchBox(combo) is not { } box) return;
        box.AppendText(e.Text);
        FocusAtEnd(box);
        e.Handled = true;
    }

    private static void FocusAtEnd(TextBox box)
    {
        box.Focus();
        box.CaretIndex = box.Text.Length;
    }
}
