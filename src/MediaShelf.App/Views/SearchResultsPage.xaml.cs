using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using MediaShelf.App.ViewModels;

namespace MediaShelf.App.Views;

/// <summary>検索の結果の 3 つの段。中身は ShellViewModel.ContentSearch.cs。</summary>
public partial class SearchResultsPage : UserControl
{
    public SearchResultsPage()
    {
        InitializeComponent();
        DataContextChanged += (_, e) =>
        {
            if (e.OldValue is ShellViewModel old)
                old.PropertyChanged -= OnShellChanged;
            if (e.NewValue is ShellViewModel shell)
                shell.PropertyChanged += OnShellChanged;
        };
    }

    private SearchTier _tier;

    private void OnShellChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName != nameof(ShellViewModel.SearchTier) || sender is not ShellViewModel shell || shell.SearchTier == _tier)
            return;
        _tier = shell.SearchTier;
        Scroller.ScrollToTop(); // 「すべて見る」は、その段の初めから
    }
}

/// <summary>探した言葉に印を付けた文。</summary>
public static class MarkedText
{
    public static readonly DependencyProperty PartsProperty = DependencyProperty.RegisterAttached("Parts", typeof(IReadOnlyList<TextPart>), typeof(MarkedText), new(null, OnChanged));

    public static IReadOnlyList<TextPart>? GetParts(DependencyObject target) => (IReadOnlyList<TextPart>?)target.GetValue(PartsProperty);

    public static void SetParts(DependencyObject target, IReadOnlyList<TextPart>? value) => target.SetValue(PartsProperty, value);

    private static void OnChanged(DependencyObject target, DependencyPropertyChangedEventArgs e)
    {
        if (target is not TextBlock text)
            return;
        text.Inlines.Clear();
        foreach (var part in (IReadOnlyList<TextPart>?)e.NewValue ?? [])
        {
            var run = new Run(part.Text);
            if (part.IsMark)
            {
                run.FontWeight = FontWeights.SemiBold;
                run.SetResourceReference(TextElement.ForegroundProperty, "WarningBrush");
            }
            text.Inlines.Add(run);
        }
    }
}
