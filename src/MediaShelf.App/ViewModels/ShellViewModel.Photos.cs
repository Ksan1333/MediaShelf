using System.Collections.ObjectModel;
using System.Data.Common;
using System.Globalization;
using System.IO;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using MediaShelf.App.Services;
using MediaShelf.Core.Catalog;
using MediaShelf.Core.Features;
using MediaShelf.Core.Jobs;
using MediaShelf.Organizing;

namespace MediaShelf.App.ViewModels;

/// <summary>写真の流れのいちばん上の帯（「○年前の今日」。写真と一緒にスクロールする）。</summary>
public sealed record PhotoMemoriesRow(string Title, IReadOnlyList<WorkRow> Rows) : GalleryRow
{
    public bool Equals(PhotoMemoriesRow? other) => other is not null && Title == other.Title && Rows.SequenceEqual(other.Rows);
    public override int GetHashCode() => Title.GetHashCode(StringComparison.Ordinal);
}

// 写真の流れ（docs/design/features/photos-timeline-map.md）。カメラで撮った写真と動画だけを、撮った月ごとに並べる。
// 一覧の中の画面なので、選ぶ・右クリック・ビューア・日付の列は、ほかの一覧と同じものを使う。
public partial class ShellViewModel
{
    public const string PhotosLabel = "写真の流れ";

    /// <summary>写真の流れの並べ方を覚える名前（メディアの Id と重ならない）。</summary>
    internal const string PhotosPageView = "photos-page";

    private readonly List<string> _photoFolders = [], _photoLeftFolders = [];
    private BackgroundJob? _photoJob;
    private int _photosVersion;

    /// <summary>「○年前の今日」を隠した日。</summary>
    private DateOnly _memoriesHidden;

    /// <summary>作品の Id → 撮った日時と場所（まだ読んでいなければ null）。</summary>
    private Dictionary<string, Photo>? _photos;

    public bool IsPhotosPage => SelectedNav is { IsPhotos: true };

    /// <summary>読み終えるまで（テスト・見本の絵）。</summary>
    internal Task PhotosLoading { get; private set; } = Task.CompletedTask;

    public bool IsReadingPhotoFacts => _photoJob is not null;

    /// <summary>「写真と動画 12,034 枚」。</summary>
    [ObservableProperty]
    public partial string PhotosText { get; private set; } = "";

    /// <summary>調べている間の知らせ（なければ空）。</summary>
    public string PhotosNote => IsReadingPhotoFacts ? "撮影日を調べています。分かったものから出ます" : "";

    [ObservableProperty]
    internal partial PhotoMemoriesRow? PhotoMemories { get; private set; }

    /// <summary>見出しの右に「この月をコレクションにする」を出すか。</summary>
    public bool CanCollectMonth => IsPhotosPage && CanCollect;

    private bool IsInPhotos(WorkSummary work) => _photos?.ContainsKey(work.Id) == true;

    private PhotoFolders PhotoPlaces => new([.. _photoFolders], [.. _photoLeftFolders]);

    private MediaViewSettings DefaultViewOfPhotos =>
        _commonView with { IsGridView = true, Masonry = true, SortBy = SortBy.Date, SortDescending = true, GroupBy = GroupBy.Month, GroupDisplay = GroupDisplay.Sections };

    /// <summary>行の日付: 写真の流れでは撮った日（「2024-07-12」）、ほかの画面では今までの日付。</summary>
    private string ShownDateOf(WorkRow row) => IsPhotosPage && _photos?.GetValueOrDefault(row.Work.Id) is { } photo
        ? photo.At.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) : row.SortDateText;

    private List<WorkRow> ByTaken(IEnumerable<WorkRow> rows)
    {
        var list = rows.Select(r => (Row: r, _photos?.GetValueOrDefault(r.Work.Id)?.At)).ToList();
        return [.. (SortDescending ? list.OrderByDescending(r => r.At) : list.OrderBy(r => r.At)).Select(r => r.Row)];
    }

    /// <summary>画面を開いた・一覧が変わった・調べ終えた: 選び直す（写真の画面を見ていなければ何もしない）。</summary>
    private void RefreshPhotos()
    {
        if (IsPhotosPage)
            PhotosLoading = LoadPhotosAsync();
        RefreshPhotoMap();
    }

    private async Task LoadPhotosAsync()
    {
        var version = ++_photosVersion;
        if (!_worksRead)
            return; // 読み終えたら、もう一度呼ばれる
        var (works, places) = (_allWorks, PhotoPlaces);
        try
        {
            var photos = await Task.Run(() => _library.FindPhotos(works, places));
            if (version != _photosVersion || !IsPhotosPage)
                return;
            var next = photos.ToDictionary(p => p.Work.Id, StringComparer.Ordinal);
            var same = _photos is { } old && old.Count == next.Count && next.All(p => old.TryGetValue(p.Key, out var o) && o.At == p.Value.At);
            _photos = next;
            if (!same)
                ApplyFilter();
            else
                UpdatePhotosBar();
            OnPropertyChanged(nameof(EmptyMessage));
        }
        catch (Exception ex) when (ex is DbException or IOException)
        {
            if (version == _photosVersion)
                StatusText = $"写真の記録を読めませんでした: {ex.Message}";
        }
    }

    /// <summary>数と「○年前の今日」を、今の一覧（絞り込みのあと）に合わせる。</summary>
    private void UpdatePhotosBar()
    {
        if (!IsPhotosPage || _photos is not { } photos)
        {
            PhotoMemories = null;
            PhotosText = IsPhotosPage ? "数えています…" : "";
            return;
        }
        PhotosText = $"写真と動画 {_filtered.Count:N0} 枚";
        PhotoMemories = null;
        var today = DateOnly.FromDateTime(_library.UtcNow().ToLocalTime());
        if (_memoriesHidden == today || !string.IsNullOrWhiteSpace(SearchText))
            return;
        if (PickMemories(_filtered, r => photos[r.Work.Id].At, today, MemoryLimit) is { } picked)
            PhotoMemories = new(picked.Title, picked.Items);
    }

    /// <summary>「○年前の今日」に出すもの（なければ null）。いくつかの年にあるときは、どの年も出るように、1 枚ずつ順に取る。</summary>
    private static (string Title, List<T> Items)? PickMemories<T>(IEnumerable<T> photos, Func<T, DateTime> takenAt, DateOnly today, int most)
    {
        var past = photos.Select(p => (Item: p, Years: PhotoDays.YearsAgo(DateOnly.FromDateTime(takenAt(p)), today))).Where(p => p.Years > 0).ToList();
        if (past.Count == 0)
            return null;
        var years = past.Select(p => p.Years).Distinct().Order().ToList();
        return ($"{string.Join("・", years.Select(y => $"{y}年前"))}の今日",
            [.. past.GroupBy(p => p.Years).SelectMany(g => Spread(g.Select(p => p.Item).ToList(), most).Select((item, n) => (item, n, g.Key)))
                .OrderBy(p => p.n).ThenBy(p => p.Key).Take(most).OrderBy(p => p.Key).Select(p => p.item)]);
    }

    private const int MemoryLimit = 14;

    private string NoPhotosText => _photos is null || IsReadingPhotoFacts ? "写真を探しています…"
        : "カメラで撮った写真と動画が、まだ見つかっていません。設定の「機能」で、写真として出すフォルダーを足せます。";

    /// <summary>続けて撮った似た写真ばかりにならないよう、全体から間をあけて選ぶ。</summary>
    internal static IEnumerable<T> Spread<T>(IReadOnlyList<T> items, int most = MemoryLimit) =>
        items.Count <= most ? items : Enumerable.Range(0, most).Select(i => items[(int)((long)i * items.Count / most)]);

    /// <summary>帯の「×」。今日は出さない。</summary>
    [RelayCommand]
    private void HideMemories()
    {
        _memoriesHidden = DateOnly.FromDateTime(_library.UtcNow().ToLocalTime());
        SaveSettings();
        UpdatePhotosBar();
        BuildRows();
        StatusText = "「○年前の今日」を、今日は隠します。明日からまた出ます";
    }

    /// <summary>見出しの「この月をコレクションにする」。見出しの名前で作り、見えている写真を入れる。</summary>
    [RelayCommand]
    private async Task CollectMonthAsync(string? label)
    {
        if (!CanCollectMonth || label is null)
            return;
        var rows = Works.Where(r => r.GroupLabel == label).ToList();
        await MakePhotoCollectionAsync($"{label}の写真", rows);
    }

    /// <summary>名前を確かめて、写真をコレクションにする（まだ開かない。Ctrl+Z で消せる）。</summary>
    private async Task<bool> MakePhotoCollectionAsync(string name, IReadOnlyList<WorkRow> rows)
    {
        if (rows.Count == 0 || _dialogs.PromptText("コレクションにする", $"写真と動画 {rows.Count:N0} 枚を入れます。ファイルは動きません。", name, "作る", [], CheckCollectionName) is not { } typed)
            return false;
        var id = await Task.Run(() => _library.CreateCollection(typed.Trim()));
        await AddWorksAsync(id, typed.Trim(), rows, made: true);
        return true;
    }

    /// <summary>画面書き出し用: サムネイルを先に読む。</summary>
    internal void LoadPhotoThumbnails() => LoadThumbnailsNow([.. (PhotoMemories?.Rows ?? []).Concat(Works.Take(120))]);

    // ---- 裏で調べる ----

    private async Task ReadPhotoFactsAsync()
    {
        var due = await Task.Run(_library.FindUnreadPhotos);
        if (due.Count == 0)
            return;
        var (ui, shown) = (SynchronizationContext.Current, DateTime.UtcNow - ShowFoundEvery);
        void Found()
        {
            // 見ている画面に、ときどき足す（並べ直しは軽くないので、残すたびにはしない）
            if (ui is null || DateTime.UtcNow - shown < ShowFoundEvery)
                return;
            shown = DateTime.UtcNow;
            ui.Post(_ => RefreshPhotosEverywhere(), null);
        }
        await RunIndexJobAsync("写真の撮影日を調べる", due.Count, job =>
        {
            _photoJob = job;
            OnPropertyChanged(nameof(PhotosNote));
        }, (progress, turns) => _library.ReadPhotos(due, progress, turns.Cancel, new JobReads(turns), Found));
        RefreshPhotosEverywhere();
    }

    private static readonly TimeSpan ShowFoundEvery = TimeSpan.FromMinutes(1);

    private void RefreshPhotosEverywhere()
    {
        foreach (var shell in Group?.Shells ?? [this])
            shell.RefreshPhotos();
    }

    // ---- 設定の「機能」の「写真」 ----

    /// <summary>カメラの記録がなくても写真として出すフォルダー。</summary>
    public ObservableCollection<string> PhotoFolders => field ??= new(_photoFolders);

    /// <summary>写真の流れに出さないフォルダー。</summary>
    public ObservableCollection<string> PhotoLeftFolders => field ??= new(_photoLeftFolders);

    [RelayCommand]
    private void AddPhotoFolder() => AddPhotoFolders("写真として出すフォルダーを選ぶ", _photoFolders, PhotoFolders);

    [RelayCommand]
    private void AddPhotoLeftFolder() => AddPhotoFolders("写真の流れに出さないフォルダーを選ぶ", _photoLeftFolders, PhotoLeftFolders);

    private void AddPhotoFolders(string title, List<string> saved, ObservableCollection<string> shown)
    {
        foreach (var path in _dialogs.PickFolders(title))
            if (!saved.Contains(path, StringComparer.OrdinalIgnoreCase))
            {
                saved.Add(path);
                shown.Add(path);
            }
        SaveSettings();
        RefreshPhotos();
    }

    [RelayCommand]
    private void RemovePhotoFolder(string? path) => RemovePhotoFolder(path, _photoFolders, PhotoFolders);

    [RelayCommand]
    private void RemovePhotoLeftFolder(string? path) => RemovePhotoFolder(path, _photoLeftFolders, PhotoLeftFolders);

    private void RemovePhotoFolder(string? path, List<string> saved, ObservableCollection<string> shown)
    {
        if (path is null || !saved.Remove(path))
            return;
        shown.Remove(path);
        SaveSettings();
        RefreshPhotos();
    }
}
