using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using MediaShelf.Core.Catalog;

namespace MediaShelf.App.ViewModels;

/// <summary>絞り込みバーの「メディア」の 1 行。チェックしたメディア（どれか）に入る作品だけを出す。</summary>
public sealed partial class MediaFilterRow(string id, string name, Func<WorkSummary, bool> contains, Action changed) : ObservableObject
{
    public string Id { get; } = id;

    public string Name { get; } = name;

    /// <summary>作品がこのメディアに入るか（メディアの項目と同じ判定）。</summary>
    public Func<WorkSummary, bool> Contains { get; } = contains;

    [ObservableProperty]
    public partial bool IsChecked { get; set; }

    partial void OnIsCheckedChanged(bool value) => changed();
}

// ---- メディアの絞り込み（2026-11-13 ユーザー希望「ギャラリーの上メニューで共通で拡張子を消してメディアボタンをいれてほしい」）----
// 前は「拡張子」（v0.56.0）で、項目を切り替えるたびに今の項目の作品をすべて読み直して拡張子を数えていた（タグの画面では重い絞り込みをもう一度走らせていた）。
// メディアは隠していないメディアの名前を並べるだけで、件数は数えない。項目を切り替えたらチェックは外す。
public sealed partial class ShellViewModel
{
    private bool _refreshingMediaFilters;

    public ObservableCollection<MediaFilterRow> MediaFilters { get; } = [];

    public bool HasMediaChoices => MediaFilters.Count > 0;

    /// <summary>メディアで絞り込んでいるか（「メディア」ボタンを強調する）。</summary>
    public bool HasMediaFilter => MediaFilters.Any(m => m.IsChecked);

    /// <summary>「メディア」ボタンの文字（選んだメディアを並べる）。</summary>
    public string MediaFilterLabel =>
        MediaFilters.Where(m => m.IsChecked).Select(m => m.Name).ToList() is { Count: > 0 } names
            ? "メディア: " + string.Join("・", names.Take(3)) + (names.Count > 3 ? $" ほか {names.Count - 3}" : "")
            : "メディア";

    /// <summary>隠していないメディアを並べ直す。keepChecks なら、同じメディアのチェックを残す（項目を切り替えたときは外す）。</summary>
    private void RefreshMediaFilters(bool keepChecks = true)
    {
        var checkedIds = keepChecks ? MediaFilters.Where(m => m.IsChecked).Select(m => m.Id).ToHashSet(StringComparer.Ordinal) : [];
        _refreshingMediaFilters = true;
        try
        {
            MediaFilters.Clear();
            foreach (var nav in ShownMediaNavs)
            {
                if (nav.Filter is { } contains)
                    MediaFilters.Add(new MediaFilterRow(nav.Media!.Id, nav.Label, contains, OnMediaFilterChanged) { IsChecked = checkedIds.Contains(nav.Media.Id) });
            }
        }
        finally
        {
            _refreshingMediaFilters = false;
        }
        NotifyMediaFilter();
    }

    private void OnMediaFilterChanged()
    {
        if (_refreshingMediaFilters)
            return;
        _filterRowHidden = false;
        NotifyMediaFilter();
        OnPropertyChanged(nameof(HasActiveFilter));
        ApplyFilter();
    }

    private void NotifyMediaFilter()
    {
        OnPropertyChanged(nameof(HasMediaChoices));
        OnPropertyChanged(nameof(CanUseMediaFilter));
        OnPropertyChanged(nameof(HasMediaFilter));
        OnPropertyChanged(nameof(MediaFilterLabel));
        OnPropertyChanged(nameof(HasWorkFilter));
    }

    /// <summary>メディアのチェックをすべて外す（「絞り込みを解除」）。</summary>
    private void ClearMediaFilters()
    {
        _refreshingMediaFilters = true;
        try
        {
            foreach (var row in MediaFilters)
                row.IsChecked = false;
        }
        finally
        {
            _refreshingMediaFilters = false;
        }
        NotifyMediaFilter();
    }

    /// <summary>メディアの名前で絞り込む（スナップショット・テスト用）。</summary>
    public void CheckMedia(string name)
    {
        if (MediaFilters.FirstOrDefault(m => m.Name == name) is { } row)
            row.IsChecked = true;
    }
}
