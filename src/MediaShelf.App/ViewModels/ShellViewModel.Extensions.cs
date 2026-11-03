using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;

namespace MediaShelf.App.ViewModels;

/// <summary>絞り込みバーの「拡張子」の 1 行（v0.56.0。設計 §7。D10）。チェックした拡張子の作品だけを出す。</summary>
public sealed partial class ExtensionFilterRow(string name, int count, Action changed) : ObservableObject
{
    /// <summary>拡張子（小文字・点なし）。拡張子のない作品は空。</summary>
    public string Name { get; } = name;

    public int Count { get; } = count;

    public string Label => Name.Length == 0 ? "（拡張子なし）" : Name;

    public string Header => $"{Label}（{Count:N0}）";

    [ObservableProperty]
    public partial bool IsChecked { get; set; }

    partial void OnIsCheckedChanged(bool value) => changed();
}

// 拡張子の絞り込み（v0.56.0。設計 §7: いま表示しているメディアに出てくる拡張子を、件数つきのチェックで並べる）
public sealed partial class ShellViewModel
{
    private bool _refreshingExtensions;

    public ObservableCollection<ExtensionFilterRow> ExtensionFilters { get; } = [];

    public bool HasExtensions => ExtensionFilters.Count > 0;

    /// <summary>拡張子で絞り込んでいるか（「拡張子」ボタンを強調する）。</summary>
    public bool HasExtensionFilter => ExtensionFilters.Any(e => e.IsChecked);

    /// <summary>「拡張子」ボタンの文字（選んだ拡張子を並べる）。</summary>
    public string ExtensionFilterLabel =>
        ExtensionFilters.Where(e => e.IsChecked).Select(e => e.Label).ToList() is { Count: > 0 } names
            ? "拡張子: " + string.Join("・", names.Take(4)) + (names.Count > 4 ? $" ほか {names.Count - 4}" : "")
            : "拡張子";

    /// <summary>
    /// いま開いている項目の作品から、拡張子と件数を作り直す（件数の多い順）。keepChecks なら、同じ拡張子のチェックを残す
    /// （項目を切り替えたときは外す）。
    /// </summary>
    private void RefreshExtensionFilters(bool keepChecks = true)
    {
        var checkedNames = keepChecks ? ExtensionFilters.Where(e => e.IsChecked).Select(e => e.Name).ToHashSet() : [];
        var works = SelectedNav?.Filter is { } filter ? _allWorks.Where(filter) : [];
        var groups = works
            .GroupBy(w => w.Extension ?? "")
            .Select(g => (Name: g.Key, Count: g.Count()))
            .OrderByDescending(g => g.Count)
            .ThenBy(g => g.Name, StringComparer.Ordinal);
        _refreshingExtensions = true;
        try
        {
            ExtensionFilters.Clear();
            foreach (var (name, count) in groups)
                ExtensionFilters.Add(new ExtensionFilterRow(name, count, OnExtensionFilterChanged) { IsChecked = checkedNames.Contains(name) });
        }
        finally
        {
            _refreshingExtensions = false;
        }
        NotifyExtensionFilter();
    }

    private void OnExtensionFilterChanged()
    {
        if (_refreshingExtensions)
            return;
        NotifyExtensionFilter();
        OnPropertyChanged(nameof(HasActiveFilter));
        ApplyFilter();
    }

    private void NotifyExtensionFilter()
    {
        OnPropertyChanged(nameof(HasExtensions));
        OnPropertyChanged(nameof(HasExtensionFilter));
        OnPropertyChanged(nameof(ExtensionFilterLabel));
    }

    /// <summary>拡張子の絞り込みに合うか（チェックがなければすべて）。</summary>
    private bool PassesExtensionFilter(Core.Catalog.WorkSummary work)
    {
        if (!ExtensionFilters.Any(e => e.IsChecked))
            return true;
        var extension = work.Extension ?? "";
        return ExtensionFilters.Any(e => e.IsChecked && e.Name == extension);
    }

    /// <summary>拡張子のチェックをすべて外す（「絞り込みを解除」）。</summary>
    private void ClearExtensionFilters()
    {
        _refreshingExtensions = true;
        try
        {
            foreach (var row in ExtensionFilters)
                row.IsChecked = false;
        }
        finally
        {
            _refreshingExtensions = false;
        }
        NotifyExtensionFilter();
    }

    /// <summary>拡張子で絞り込む（スナップショット・テスト用）。</summary>
    public void CheckExtension(string name)
    {
        if (ExtensionFilters.FirstOrDefault(e => e.Name == name) is { } row)
            row.IsChecked = true;
    }
}
