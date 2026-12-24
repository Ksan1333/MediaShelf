using System.Data.Common;
using System.IO;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using MediaShelf.App.Services;
using MediaShelf.Core.Catalog;
using MediaShelf.Core.Features;
using MediaShelf.Core.Model;
using MediaShelf.Core.Platform;
using Microsoft.ML.OnnxRuntime;

namespace MediaShelf.App.ViewModels;

/// <summary>検索の結果の見せ方。Overview は 3 つの段を並べ、ほかはその段だけを出す。</summary>
public enum SearchTier
{
    Overview,
    Names,
    Texts,
    Pictures,
}

/// <summary>抜き出した文の一部。IsMark は、探した言葉。</summary>
public sealed record TextPart(string Text, bool IsMark);

/// <summary>中身の文字が合ったファイルの行。</summary>
public sealed record TextHitRow(string Name, string Note, IReadOnlyList<TextPart> Parts, string Action, ContentHit Hit)
{
    public string Path => Hit.Path;
}

/// <summary>検索の結果の絵。File は、意味で見つけた画像（名前で見つけた作品なら null）。</summary>
public sealed record SearchTile(WorkRow Row, string Name, string Badge, ContentHit? File = null)
{
    public bool HasBadge => Badge.Length > 0;
    public bool HasPicture => false; // 絵は、いつも作品のもの（WorkTile.xaml）
    public System.Windows.Media.ImageSource? Picture => null;
    public string ToolTip => Name;
}

// 検索の 3 つの段（docs/design/features/search.md）。名前・タグの検索はこれまでの一覧のまま。書類の中身の文字か、意味で近い画像が見つかったときだけ、
// 一覧の代わりに 3 つの段を並べて出す。
public partial class ShellViewModel
{
    private const int OverviewNames = 12, OverviewTexts = 5, OverviewPictures = 16;

    /// <summary>1 つの段で出す数の上限。</summary>
    private const int MaxContentHits = 200;

    private sealed record ContentFound(IReadOnlyList<ContentHit> Texts, IReadOnlyList<ContentHit> Pictures);

    private int _contentVersion;
    private string _contentQuery = "";
    private ContentFound _contentFound = new([], []);
    private bool _wasSearchResults;

    /// <summary>探し終えるまで（テスト・見本の絵）。</summary>
    internal Task ContentSearching { get; private set; } = Task.CompletedTask;

    /// <summary>今の見せ方。検索欄を空にするまで覚えておく（「すべて見る」のあと、言葉を足しても戻らない）。</summary>
    public SearchTier SearchTier { get; private set; }

    public IReadOnlyList<SearchTile> SearchNames { get; private set; } = [];
    public IReadOnlyList<TextHitRow> SearchTexts { get; private set; } = [];
    public IReadOnlyList<SearchTile> SearchPictures { get; private set; } = [];

    public bool HasSearchNames => SearchTier == SearchTier.Overview && SearchNames.Count > 0;
    public bool HasSearchTexts => SearchTier != SearchTier.Pictures && SearchTexts.Count > 0;
    public bool HasSearchPictures => SearchTier != SearchTier.Texts && SearchPictures.Count > 0;
    public bool IsSearchOverview => SearchTier == SearchTier.Overview;
    public bool IsOneSearchTier => !IsSearchOverview;
    public bool HasMoreTexts => IsSearchOverview && SearchTexts.Count > OverviewTexts;
    public bool HasMorePictures => IsSearchOverview && SearchPictures.Count > OverviewPictures;

    public IReadOnlyList<TextHitRow> ShownSearchTexts => IsSearchOverview ? [.. SearchTexts.Take(OverviewTexts)] : SearchTexts;
    public IReadOnlyList<SearchTile> ShownSearchPictures => IsSearchOverview ? [.. SearchPictures.Take(OverviewPictures)] : SearchPictures;

    public string SearchNamesNote => $"{_filtered.Count:N0} 件";
    public string SearchTextsNote => $"書類と、文字に起こした動画・{SearchTexts.Count:N0}{(_contentFound.Texts.Count == MaxContentHits ? "＋" : "")} 件";
    public string SearchPicturesNote => "言葉に近い絵から順";

    private bool HasContentHits => SearchTexts.Count + SearchPictures.Count > 0;

    /// <summary>中身か意味で探せる一覧か（フォルダー画面・新着の整理・作者やタグの画面・グループの中では、名前だけで探す）。</summary>
    private bool CanSearchContents => ShowGalleryFilterBar && !IsInboxScreen && !IsFolderMode && !IsAuthorView && !IsTagView && !IsCollectionView && _openGroup is null && !IsFolderScopedList
        && (SearchesTexts || IsFeatureOn(Feature.SemanticSearch));

    private bool SearchesTexts => IsFeatureOn(Feature.ContentSearch) || IsFeatureOn(Feature.Transcripts);

    /// <summary>一覧の代わりに、検索の結果の段を出しているか。</summary>
    public bool IsSearchResults => SearchTier != SearchTier.Names && HasContentHits && CanSearchContents;

    public bool ShowWorkList => !IsSearchResults;

    /// <summary>名前の結果だけを見ていて、中身・意味でも見つかっている。</summary>
    public bool CanGoBackToSearch => SearchTier == SearchTier.Names && HasContentHits && CanSearchContents;

    public string BackToSearchText => "← 中身で見つかったものも見る";

    /// <summary>一覧を作り直した: 言葉が変わっていれば探し直し、同じなら絞り込みだけをかけ直す。</summary>
    private void RefreshContentSearch()
    {
        var query = SearchText?.Trim() ?? "";
        if (query.Length == 0)
            SearchTier = SearchTier.Overview;
        if (!CanSearchContents || ContentSearch.Terms(query).Count == 0)
        {
            _contentVersion++;
            (_contentQuery, _contentFound) = ("", new([], []));
        }
        else if (query != _contentQuery)
        {
            _contentQuery = query;
            ContentSearching = SearchContentsAsync(query); // 見つかるまでは、前の結果のまま
            return;
        }
        ShowContentHits();
    }

    private async Task SearchContentsAsync(string query)
    {
        var version = ++_contentVersion;
        var (works, matchers) = (_allWorks, _matchers);
        var (texts, pictures) = (SearchesTexts, IsFeatureOn(Feature.SemanticSearch));
        bool InMedia(string id, WorkSummary work) => matchers.Any(m => m.Media.Id == id && m.Contains(work));
        ContentFound found;
        string? problem = null;
        try
        {
            found = await Task.Run(() => new ContentFound(
                texts ? _library.SearchTexts(query, MaxContentHits, works, InMedia) : [],
                pictures ? _library.SearchPictures(query, MaxContentHits, works, InMedia) : []));
        }
        catch (Exception ex) when (ex is DbException or IOException or UnauthorizedAccessException or InvalidDataException or OnnxRuntimeException)
        {
            (found, problem) = (new([], []), ex.Message);
        }
        if (version != _contentVersion)
            return;
        _contentFound = found;
        ShowContentHits();
        if (problem is not null)
            StatusText = $"中身を探せませんでした: {problem}";
    }

    /// <summary>見つけたものから、今の画面と絞り込みに合うものだけを出す。</summary>
    private void ShowContentHits()
    {
        _contentHitsStale = false;
        if (_contentFound.Texts.Count + _contentFound.Pictures.Count == 0 || SelectedNav?.Filter is not { } filter)
        {
            (SearchNames, SearchTexts, SearchPictures) = ([], [], []);
            RaiseContentSearch();
            return;
        }
        var works = ShownFilters(filter).Work;
        var rows = MakeRowFilter();
        bool Shown(ContentHit hit) => hit.Work is { } work ? works(work) && rows(RowFor(work)) : IsShownOutside(hit.Path);
        SearchTexts = [.. _contentFound.Texts.Where(h => IsFeatureOn(IsTimed(h.Path) ? Feature.Transcripts : Feature.ContentSearch) && Shown(h)).Select(TextRow)];
        SearchPictures = [.. _contentFound.Pictures.Where(Shown).Select(PictureTile)];
        SearchNames = [.. _filtered.Take(OverviewNames).Select(r => new SearchTile(r, r.DisplayName, ""))];
        RaiseContentSearch();
    }

    /// <summary>作品でないファイル（Word など）を出すか。タグなどで絞っている間は出さず、メディアの画面では、そのメディアのフォルダーのものだけ。</summary>
    private bool _contentHitsStale;

    /// <summary>作品が変わった・消えた・隠れた: 出している「中身で見つかったもの」にも反映する。</summary>
    private void FollowContentHits(IReadOnlyList<WorkChange> changes)
    {
        if (_contentFound.Texts.Count + _contentFound.Pictures.Count == 0)
            return;
        var now = changes.Where(c => c.Before is not null).DistinctBy(c => c.Before!.Id).ToDictionary(c => c.Before!.Id, c => c.After, StringComparer.Ordinal);
        IReadOnlyList<ContentHit> Follow(IReadOnlyList<ContentHit> hits) => !hits.Any(h => h.Work is { } w && now.ContainsKey(w.Id)) ? hits
            : [.. hits.Select(h => h.Work is { } w && now.TryGetValue(w.Id, out var after) ? after is null ? null : h with { Work = after } : h).OfType<ContentHit>()];
        var found = new ContentFound(Follow(_contentFound.Texts), Follow(_contentFound.Pictures));
        if (ReferenceEquals(found.Texts, _contentFound.Texts) && ReferenceEquals(found.Pictures, _contentFound.Pictures))
            return;
        _contentFound = found;
        _contentHitsStale = true;
    }

    /// <summary>鍵をかけた・開けた・閉じた: 前の結果は出さずに、探し直す。</summary>
    private void SearchContentsAgain()
    {
        if (_contentQuery.Length == 0)
            return;
        _contentVersion++;
        (_contentQuery, _contentFound) = ("", new([], []));
        ShowContentHits();
        RefreshContentSearch();
    }

    private bool IsShownOutside(string path)
    {
        if (HasActiveFilter)
            return false;
        var media = _matchers.Where(m => _roots.Any(r => r.CurrentPath is { } root && IsUnderFolder(path, root)
            && m.InFolders(r.Root.Id, Path.GetRelativePath(root, path)))).Select(m => m.Media).ToList();
        return SelectedNav?.Media is { } shown ? media.Any(m => m.Id == shown.Id)
            : _openMedia is { } open ? media.Any(m => m.Id == open)
            : media.Count == 0 || media.Any(m => !m.Hidden);
    }

    private static TextHitRow TextRow(ContentHit hit)
    {
        var parts = new List<TextPart>();
        var at = 0;
        foreach (var (start, length) in hit.Excerpt.Marks)
        {
            if (start > at)
                parts.Add(new(hit.Excerpt.Text[at..start], false));
            parts.Add(new(hit.Excerpt.Text.Substring(start, length), true));
            at = start + length;
        }
        if (at < hit.Excerpt.Text.Length)
            parts.Add(new(hit.Excerpt.Text[at..], false));
        var (kind, place, action) = Path.GetExtension(hit.Path).ToLowerInvariant() switch
        {
            ".pdf" => ("PDF", $"{hit.Place} ページ目", $"{hit.Place} ページから開く"),
            ".docx" => ("Word", "", "開く"),
            ".xlsx" => ("Excel", hit.Place > 0 ? $"{hit.Place} 枚目のシート" : "", "開く"),
            ".pptx" => ("PowerPoint", hit.Place > 0 ? $"{hit.Place} 枚目" : "", "開く"),
            _ when IsTimed(hit.Path) => (FileClassifier.Classify(hit.Path) == FileCategory.Audio ? "音声" : "動画", PlayerViewModel.Clock(hit.Place / 1000.0), $"{PlayerViewModel.Clock(hit.Place / 1000.0)} から再生"),
            _ => (FileClassifier.Classify(hit.Path) == FileCategory.Image ? "画像" : "テキスト", "", "開く"),
        };
        var note = string.Join("・", new[] { kind, place, hit.Count > 1 ? $"ほか {hit.Count - 1:N0} か所" : "" }.Where(t => t.Length > 0));
        return new(Path.GetFileName(hit.Path), note, parts, action, hit);
    }

    private static bool IsTimed(string path) => FileClassifier.Classify(path) is FileCategory.Video or FileCategory.Audio;

    private SearchTile PictureTile(ContentHit hit)
    {
        var work = RowFor(hit.Work!);
        if (hit.Work!.Unit == WorkUnit.File)
            return new(work, work.DisplayName, "", hit);
        // 作品の中の 1 枚は、その絵を出す（ぼかしは作品のとおり）
        var row = new WorkRow(LooseFileWork(hit.Path, Path.GetFileName(hit.Path), 0, hit.Work.UpdatedAt), "", RootState.Online, _thumbnails is null ? null : RequestThumbnail, _thumbnailBudget)
        {
            IsBlurred = work.IsBlurred,
            BlurRadius = work.BlurRadius,
        };
        return new(row, work.DisplayName, "", hit);
    }

    private void RaiseContentSearch()
    {
        foreach (var name in (string[])[nameof(SearchTier), nameof(SearchNames), nameof(ShownSearchTexts), nameof(ShownSearchPictures), nameof(HasSearchNames), nameof(HasSearchTexts),
                     nameof(HasSearchPictures), nameof(HasMoreTexts), nameof(HasMorePictures), nameof(IsSearchOverview), nameof(IsOneSearchTier), nameof(SearchNamesNote), nameof(SearchTextsNote),
                     nameof(SearchPicturesNote), nameof(ShowWorkList), nameof(CanGoBackToSearch), nameof(IsSearchResults)])
            OnPropertyChanged(name);
        if (IsSearchResults && !_wasSearchResults)
            ClearSelection(); // 見えない一覧で選んだものを、キーで消したりしない
        _wasSearchResults = IsSearchResults;
    }

    /// <summary>「すべて見る」・段を並べた形に戻る。</summary>
    [RelayCommand]
    internal void ShowSearchTier(string? tier)
    {
        if (!Enum.TryParse(tier, out SearchTier next))
            return;
        SearchTier = next;
        RaiseContentSearch();
    }

    /// <summary>画面書き出し用: サムネイルを先に読む。</summary>
    internal void LoadSearchThumbnails() => LoadThumbnailsNow([.. SearchNames.Concat(SearchPictures).Select(t => t.Row)]);

    [RelayCommand]
    private Task OpenSearchTileAsync(SearchTile? tile) =>
        tile is null ? Task.CompletedTask : tile.File is { Work.Unit: not WorkUnit.File } inside ? OpenFileAsync(inside.Path) : OpenItemAsync(tile.Row);

    [RelayCommand]
    private void RevealSearchTile(SearchTile? tile)
    {
        if ((tile?.File?.Path ?? (tile is null ? null : FullPathOf(tile.Row))) is { } path)
            ShowPlaceOf(path, tile!.Name);
    }

    [RelayCommand]
    private void RevealTextHit(TextHitRow? row)
    {
        if (row is not null)
            ShowPlaceOf(row.Path, row.Name);
    }

    /// <summary>次に開く動画を始める位置（中身の文字で見つけた所から見る）。</summary>
    private long? _openAtMs;

    /// <summary>見つけたページ・時刻から開く。アプリの中で見られないもの（Word など）は、いつものアプリで開く。</summary>
    [RelayCommand]
    internal async Task OpenTextHitAsync(TextHitRow? row)
    {
        if (row is null)
            return;
        var (path, place) = (row.Path, row.Hit.Place);
        var category = FileClassifier.Classify(path);
        var isPdf = category == FileCategory.Pdf;
        if (!isPdf && !IsTimed(path) && category != FileCategory.Image && !WorkContentsViewModel.IsTextFile(path))
        {
            OpenInBackground(() => _opener.Open(path), result => result == OpenResult.Opened ? $"「{row.Name}」を開きました" : $"「{row.Name}」を開けませんでした");
            return;
        }
        _openAtMs = IsTimed(path) ? place : null;
        if (row.Hit.Work is { Unit: WorkUnit.File } work)
            await OpenItemAsync(RowFor(work)); // 続きから・見た記録も、いつものとおり
        else
            await OpenFileAsync(path);
        _openAtMs = null;
        if (isPdf && Viewer is { } viewer && place >= 1 && place <= viewer.PageCount)
            viewer.ShowPage(place - 1);
    }
}
