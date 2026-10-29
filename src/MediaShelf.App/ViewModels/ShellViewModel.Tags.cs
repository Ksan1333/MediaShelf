using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using MediaShelf.App.Services;
using MediaShelf.Core.Catalog;
using MediaShelf.Core.Model;

namespace MediaShelf.App.ViewModels;

/// <summary>タグの絞り込みの状態（含む・除く）。</summary>
public enum TagFilterState
{
    None,
    Include,
    Exclude,
}

/// <summary>絞り込みバーの「タグ」の 1 行。クリックで 指定なし → 含む → 除く → 指定なし と切り替える。</summary>
public sealed partial class TagFilterRow(string name, int count) : ObservableObject
{
    public string Name { get; } = name;
    public int Count { get; } = count;
    public string Key { get; } = TagNames.Key(name);
    public string Header => $"{Name}（{Count}）";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsIncluded), nameof(IsExcluded), nameof(ChipText), nameof(StateMark))]
    public partial TagFilterState State { get; set; }

    public bool IsIncluded => State == TagFilterState.Include;
    public bool IsExcluded => State == TagFilterState.Exclude;

    /// <summary>絞り込みバーに並べる札の文字（含むは「＋」、除くは「－」）。</summary>
    public string ChipText => (State == TagFilterState.Exclude ? "－ " : "＋ ") + Name;

    /// <summary>タグのメニューの行頭の印（含む「＋」・除く「－」）。</summary>
    public string StateMark => State switch { TagFilterState.Include => "＋", TagFilterState.Exclude => "－", _ => "" };
}

// お気に入り・タグ・絞り込みバー（§5.3）
public sealed partial class ShellViewModel
{
    /// <summary>ライブラリで使われているタグ（作品数の多い順）。絞り込みバーとタグの編集の候補に使う。</summary>
    public ObservableCollection<TagFilterRow> TagFilters { get; } = [];

    /// <summary>含む・除くを指定したタグ（絞り込みバーに札で並べる）。</summary>
    public IReadOnlyList<TagFilterRow> ActiveTagFilters => TagFilters.Where(t => t.State != TagFilterState.None).ToList();

    public bool HasTags => TagFilters.Count > 0;

    /// <summary>タグで絞り込んでいるか（「タグ」ボタンを強調する）。</summary>
    public bool HasTagFilter => TagFilters.Any(t => t.State != TagFilterState.None);

    /// <summary>「含む」タグが 2 つ以上のときだけ、すべて含む／どれかを含むの切り替えを出す。</summary>
    public bool ShowTagMatch => TagFilters.Count(t => t.State == TagFilterState.Include) >= 2;

    [ObservableProperty]
    public partial bool FavoritesOnly { get; set; }

    // 年齢区分ごとの表示（作品の実際の区分＝作品の値、なければフォルダーの既定で判定）
    [ObservableProperty]
    public partial bool ShowUnrated { get; set; }

    [ObservableProperty]
    public partial bool ShowGeneral { get; set; }

    [ObservableProperty]
    public partial bool ShowR15 { get; set; }

    [ObservableProperty]
    public partial bool ShowR18 { get; set; }

    /// <summary>「含む」タグを全部持つ作品（AND）か、どれかを持つ作品（OR）か。</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsTagMatchAny), nameof(TagMatchLabel))]
    public partial bool TagMatchAll { get; set; }

    public bool IsTagMatchAny => !TagMatchAll;
    public string TagMatchLabel => TagMatchAll ? "すべて含む" : "どれかを含む";

    /// <summary>年齢区分ボタンの文字（全部表示なら「年齢区分」）。</summary>
    public string AgeFilterLabel
    {
        get
        {
            var shown = new[] { (ShowUnrated, "未分類"), (ShowGeneral, "一般"), (ShowR15, "R15"), (ShowR18, "R18") };
            return shown.All(s => s.Item1) ? "年齢区分"
                : shown.Any(s => s.Item1) ? "年齢区分: " + string.Join("・", shown.Where(s => s.Item1).Select(s => s.Item2))
                : "年齢区分: なし";
        }
    }

    public bool IsAgeFiltered => !(ShowUnrated && ShowGeneral && ShowR15 && ShowR18);

    /// <summary>何か絞り込んでいるか（「絞り込みを解除」を出す）。</summary>
    public bool HasActiveFilter => FavoritesOnly || IsAgeFiltered || TagFilters.Any(t => t.State != TagFilterState.None);

    private void InitFilters()
    {
        ShowUnrated = ShowGeneral = ShowR15 = ShowR18 = true;
        TagMatchAll = true;
    }

    partial void OnFavoritesOnlyChanged(bool value) => OnFiltersChanged();
    partial void OnShowUnratedChanged(bool value) => OnFiltersChanged();
    partial void OnShowGeneralChanged(bool value) => OnFiltersChanged();
    partial void OnShowR15Changed(bool value) => OnFiltersChanged();
    partial void OnShowR18Changed(bool value) => OnFiltersChanged();
    partial void OnTagMatchAllChanged(bool value) => OnFiltersChanged();

    private void OnFiltersChanged()
    {
        OnPropertyChanged(nameof(AgeFilterLabel));
        OnPropertyChanged(nameof(IsAgeFiltered));
        OnPropertyChanged(nameof(HasActiveFilter));
        OnPropertyChanged(nameof(ActiveTagFilters));
        OnPropertyChanged(nameof(HasTagFilter));
        OnPropertyChanged(nameof(ShowTagMatch));
        ApplyFilter();
    }

    /// <summary>お気に入り・年齢区分・タグの絞り込みに合うか。</summary>
    private bool PassesFilters(WorkRow row)
    {
        var work = row.Work;
        if (FavoritesOnly && !work.IsFavorite)
            return false;
        var shown = work.EffectiveAgeRating switch
        {
            AgeRating.General => ShowGeneral,
            AgeRating.R15 => ShowR15,
            AgeRating.R18 => ShowR18,
            _ => ShowUnrated,
        };
        if (!shown)
            return false;
        var include = new List<string>();
        foreach (var tag in TagFilters)
        {
            if (tag.State == TagFilterState.Exclude && row.TagKeys.Contains(tag.Key))
                return false;
            if (tag.State == TagFilterState.Include)
                include.Add(tag.Key);
        }
        return include.Count == 0
            || (TagMatchAll ? include.All(row.TagKeys.Contains) : include.Any(row.TagKeys.Contains));
    }

    /// <summary>読み込んだ作品からタグの一覧を作り直す（含む・除くの指定は名前で引き継ぐ）。</summary>
    private void RefreshTagFilters()
    {
        var states = TagFilters.Where(t => t.State != TagFilterState.None).ToDictionary(t => t.Key, t => t.State);
        var tags = _allWorks
            .SelectMany(w => w.Tags)
            .GroupBy(TagNames.Key)
            .Select(g => (Name: g.First(), Count: g.Count()))
            .OrderByDescending(t => t.Count)
            .ThenBy(t => t.Name, StringComparer.CurrentCulture);
        TagFilters.Clear();
        foreach (var (name, count) in tags)
        {
            var row = new TagFilterRow(name, count);
            if (states.TryGetValue(row.Key, out var state))
                row.State = state;
            TagFilters.Add(row);
        }
        OnPropertyChanged(nameof(HasTags));
        OnPropertyChanged(nameof(ActiveTagFilters));
        OnPropertyChanged(nameof(HasActiveFilter));
        OnPropertyChanged(nameof(HasTagFilter));
        OnPropertyChanged(nameof(ShowTagMatch));
    }

    /// <summary>タグの行をクリック: 指定なし → 含む → 除く → 指定なし。</summary>
    [RelayCommand]
    private void CycleTagFilter(TagFilterRow? tag)
    {
        if (tag is null)
            return;
        tag.State = tag.State switch
        {
            TagFilterState.None => TagFilterState.Include,
            TagFilterState.Include => TagFilterState.Exclude,
            _ => TagFilterState.None,
        };
        OnFiltersChanged();
    }

    /// <summary>絞り込みバーの札の × で、そのタグの指定を外す。</summary>
    [RelayCommand]
    private void RemoveTagFilter(TagFilterRow? tag)
    {
        if (tag is null)
            return;
        tag.State = TagFilterState.None;
        OnFiltersChanged();
    }

    [RelayCommand]
    private void ToggleTagMatch() => TagMatchAll = !TagMatchAll;

    [RelayCommand]
    private void ToggleFavoritesOnly() => FavoritesOnly = !FavoritesOnly;

    [RelayCommand]
    private void ClearFilters()
    {
        foreach (var tag in TagFilters)
            tag.State = TagFilterState.None;
        FavoritesOnly = false;
        ShowUnrated = ShowGeneral = ShowR15 = ShowR18 = true;
        OnFiltersChanged();
    }

    /// <summary>タグを含む絞り込みにする（スナップショット・テスト用）。</summary>
    public void IncludeTag(string name)
    {
        if (TagFilters.FirstOrDefault(t => t.Key == TagNames.Key(name)) is { } tag)
        {
            tag.State = TagFilterState.Include;
            OnFiltersChanged();
        }
    }

    /// <summary>右クリックの「お気に入りに追加／外す」。</summary>
    [RelayCommand]
    private async Task ToggleFavoriteAsync(WorkRow? row)
    {
        row ??= SelectedWork;
        if (row is null)
            return;
        var work = row.Work;
        var favorite = !work.IsFavorite;
        await Task.Run(() => _library.SetFavorite([work], favorite));
        StatusText = favorite ? $"「{row.Title}」をお気に入りに追加しました" : $"「{row.Title}」をお気に入りから外しました";
        await ReloadAsync();
        SelectedWork = Works.FirstOrDefault(w => w.Work.Id == work.Id);
    }

    /// <summary>右クリックの「タグを編集…」。名前から読み取った候補と、使われているタグを候補に出す。</summary>
    [RelayCommand]
    private async Task EditTagsAsync(WorkRow? row)
    {
        row ??= SelectedWork;
        if (row is null)
            return;
        var work = row.Work;
        var existing = TagFilters.Select(t => new TagCount(t.Name, t.Count)).ToList();
        var tags = _dialogs.EditTags($"「{row.Title}」のタグ", work.Tags, work.TagCandidates.ToList(), existing);
        if (tags is null)
            return;
        var error = await Task.Run(() => _library.SetWorkTags(work, tags));
        if (error is not null)
        {
            StatusText = $"「{row.Title}」のタグを保存できませんでした: {error}";
            return;
        }
        StatusText = tags.Count == 0 ? $"「{row.Title}」のタグをすべて外しました" : $"「{row.Title}」のタグ: {string.Join("、", tags)}";
        await ReloadAsync();
        SelectedWork = Works.FirstOrDefault(w => w.Work.Id == work.Id);
    }
}
