using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics.CodeAnalysis;
using System.IO;
using System.Windows.Data;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using MediaShelf.App.Services;
using MediaShelf.Core.Catalog;
using MediaShelf.Core.Model;
using MediaShelf.Core.Platform;

namespace MediaShelf.App.ViewModels;

/// <summary>
/// ナビゲーションの項目。Glyph は Segoe Fluent Icons の文字。Filter が null の項目は未実装（選べない）。
/// Section ごとに見出しを付けて表示する（空の Section は見出しなし）。
/// </summary>
public sealed record NavItem(string Section, string Label, string Glyph, Func<WorkSummary, bool>? Filter)
{
    public bool IsEnabled => Filter is not null;
}

public sealed record RootRow(string Name, string StateLabel);

public sealed partial class ShellViewModel : ObservableObject
{
    /// <summary>同時に作るサムネイルの数。</summary>
    private const int ThumbnailConcurrency = 3;

    private readonly LibraryService _library;
    private readonly IFileOpener _opener;
    private readonly IDialogService _dialogs;
    private readonly ThumbnailService? _thumbnails;
    private readonly SemaphoreSlim _thumbnailGate = new(ThumbnailConcurrency);
    private readonly ViewSettingsStore? _settings;
    private readonly IClipboardService _clipboard;
    private readonly HashSet<string> _collapsedGroups = [];
    private IReadOnlyList<WorkSummary> _allWorks = [];
    private IReadOnlyList<RootStatus> _roots = [];
    private List<WorkRow> _filtered = [];
    private double _availableWidth;

    /// <summary>グループ化の順序（種類はナビゲーションと同じ順）。</summary>
    private static readonly MediaKind[] KindOrder =
        [MediaKind.Video, MediaKind.Manga, MediaKind.Audio, MediaKind.Game, MediaKind.Image, MediaKind.Photo, MediaKind.Mixed];

    public ShellViewModel(LibraryService library, IFileOpener opener, IDialogService dialogs,
        ThumbnailService? thumbnails = null, ViewSettingsStore? settings = null, IClipboardService? clipboard = null)
    {
        _library = library;
        _clipboard = clipboard ?? new WpfClipboardService();
        _opener = opener;
        _dialogs = dialogs;
        _thumbnails = thumbnails;
        // 画面構成は §4。セクション分けはユーザー指定（2026-10-28）
        NavItems =
        [
            new("", "ホーム", "", null),
            new("ライブラリ", "すべて", "", _ => true),
            new("ライブラリ", "動画", "", w => w.Kind == MediaKind.Video),
            new("ライブラリ", "アニメ", "", null),
            new("ライブラリ", "マンガ", "", w => w.Kind == MediaKind.Manga),
            new("ライブラリ", "音声", "", w => w.Kind == MediaKind.Audio),
            new("ライブラリ", "ゲーム", "", w => w.Kind == MediaKind.Game),
            new("ライブラリ", "画像", "", w => w.Kind is MediaKind.Image or MediaKind.Photo),
            new("整理", "受信箱", "", null),
            new("整理", "要確認", "", w => w.NeedsReview || w.Kind == MediaKind.Mixed),
            new("整理", "フォルダー", "", null),
            new("整理", "整理", "", null),
            new("コレクション", "棚", "", null),
            new("アプリ", "ガイド", "", null),
            new("アプリ", "設定", "", null),
        ];
        var nav = new ListCollectionView(NavItems.ToList());
        nav.GroupDescriptions.Add(new PropertyGroupDescription(nameof(NavItem.Section)));
        NavView = nav;
        SearchText = "";
        Works = [];
        Rows = [];
        var view = settings?.Load() ?? new ViewSettings();
        CardSize = view.CardSize;
        GroupBy = view.GroupBy;
        IsGridView = view.IsGridView;
        CardWidth = MinCardWidthFor(CardSize);
        ColumnCount = 5;
        SelectedNav = NavItems.First(n => n.IsEnabled);
        StatusText = "フォルダーを追加すると作品を読み込みます";
        // 読み込んだ値をそのまま書き戻さないよう、最後に設定する
        _settings = settings;
    }

    public IReadOnlyList<NavItem> NavItems { get; }

    /// <summary>サイドバー用（セクションごとにまとめたもの）。</summary>
    public ICollectionView NavView { get; }

    public ObservableCollection<RootRow> Roots { get; } = [];

    [ObservableProperty]
    public partial NavItem SelectedNav { get; set; }

    [ObservableProperty]
    public partial string SearchText { get; set; }

    [ObservableProperty]
    public partial IReadOnlyList<WorkRow> Works { get; private set; }

    /// <summary>カード表示用に Works を ColumnCount ずつ区切った行（グループ化中は見出し行を挟む）。</summary>
    [ObservableProperty]
    public partial IReadOnlyList<GalleryRow> Rows { get; private set; }

    /// <summary>リスト表示用（グループ化中はグループ見出し付き）。</summary>
    [ObservableProperty]
    public partial ICollectionView? ListItems { get; private set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ViewMode), nameof(CardTitleFontSize), nameof(CardSubtitleFontSize))]
    public partial CardSize CardSize { get; set; }

    /// <summary>カード下のファイル名の欄は小さめにする（ユーザー指定 2026-10-29）。タイトルは 1 行で、全文はツールチップ。</summary>
    public double CardTitleFontSize => CardSize switch
    {
        CardSize.Small => 11,
        CardSize.Large => 13,
        _ => 12,
    };

    public double CardSubtitleFontSize => CardSize == CardSize.Small ? 10 : 11;

    /// <summary>右クリックメニューのチェック用: カード表示ならカードの大きさ、リスト表示なら "Details"。</summary>
    public string ViewMode => IsGridView ? CardSize.ToString() : "Details";

    [ObservableProperty]
    public partial GroupBy GroupBy { get; set; }

    /// <summary>カードの列数。表示幅に合わせて View が設定する。</summary>
    [ObservableProperty]
    public partial int ColumnCount { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ThumbHeight))]
    public partial double CardWidth { get; private set; }

    /// <summary>サムネイル部分の高さ（4:3）。</summary>
    public double ThumbHeight => Math.Round(CardWidth * 0.75);

    public const double CardGap = 16;

    /// <summary>カードの最小幅。表示幅に余りがあれば、この幅以上に広げて横いっぱいに並べる。</summary>
    public static double MinCardWidthFor(CardSize size) => size switch
    {
        CardSize.Small => 140,
        CardSize.Large => 280,
        _ => 190,
    };

    /// <summary>表示幅から、最小幅以上で横いっぱいに並ぶ列数とカード幅を決める。</summary>
    public void SetCardLayout(double availableWidth)
    {
        if (availableWidth <= 0)
            return;
        _availableWidth = availableWidth;
        var minWidth = MinCardWidthFor(CardSize);
        var columns = Math.Max(1, (int)((availableWidth + CardGap) / (minWidth + CardGap)));
        CardWidth = Math.Floor((availableWidth + CardGap) / columns - CardGap);
        ColumnCount = columns;
    }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsListView), nameof(ViewMode))]
    public partial bool IsGridView { get; set; }

    partial void OnIsGridViewChanged(bool value) => SaveSettings();

    partial void OnCardSizeChanged(CardSize value)
    {
        SetCardLayout(_availableWidth);
        SaveSettings();
    }

    partial void OnGroupByChanged(GroupBy value)
    {
        _collapsedGroups.Clear();
        ApplyGrouping();
        SaveSettings();
    }

    private void SaveSettings() => _settings?.Save(new ViewSettings(CardSize, GroupBy, IsGridView));

    public bool IsListView => !IsGridView;

    [ObservableProperty]
    public partial WorkRow? SelectedWork { get; set; }

    [ObservableProperty]
    public partial string StatusText { get; set; }

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(AddRootCommand))]
    public partial bool IsScanning { get; private set; }

    public bool IsEmpty => Works.Count == 0;

    public string CountText => $"{Works.Count:N0} 件";

    public string EmptyMessage => _allWorks.Count == 0
        ? "まだ作品が登録されていません。「フォルダーを追加」から登録してください。"
        : "条件に合う作品はありません。";

    partial void OnSelectedNavChanged(NavItem value) => ApplyFilter();

    partial void OnSearchTextChanged(string value) => ApplyFilter();

    partial void OnColumnCountChanged(int value) => BuildRows();

    partial void OnWorksChanged(IReadOnlyList<WorkRow> value)
    {
        OnPropertyChanged(nameof(IsEmpty));
        OnPropertyChanged(nameof(EmptyMessage));
        OnPropertyChanged(nameof(CountText));
        BuildRows();
        var list = new ListCollectionView(value.ToList());
        if (GroupBy != GroupBy.None)
            list.GroupDescriptions.Add(new PropertyGroupDescription(nameof(WorkRow.GroupLabel)));
        ListItems = list;
    }

    partial void OnSelectedWorkChanged(WorkRow? oldValue, WorkRow? newValue)
    {
        if (oldValue is not null) oldValue.IsSelected = false;
        if (newValue is not null) newValue.IsSelected = true;
    }

    private void BuildRows()
    {
        var columns = Math.Max(1, ColumnCount);
        var rows = new List<GalleryRow>((Works.Count + columns - 1) / columns);
        if (GroupBy == GroupBy.None)
        {
            AddCardRows(rows, Works, columns);
        }
        else
        {
            // Works はグループ順に並んでいるので、同じ見出しは連続している
            foreach (var group in Works.GroupBy(r => r.GroupLabel))
            {
                var items = group.ToList();
                var collapsed = _collapsedGroups.Contains(group.Key);
                rows.Add(new GroupHeaderRow(group.Key, items.Count, collapsed, GroupBy == GroupBy.Kind ? items[0].Kind : null));
                if (!collapsed)
                    AddCardRows(rows, items, columns);
            }
        }
        Rows = rows;
    }

    private static void AddCardRows(List<GalleryRow> rows, IReadOnlyList<WorkRow> items, int columns)
    {
        for (var i = 0; i < items.Count; i += columns)
            rows.Add(new CardRow(items.Skip(i).Take(columns).ToArray()));
    }

    /// <summary>絞り込み結果をグループ順に並べ替える。グループ内はタイトルの自然順（DB の順）のまま。</summary>
    private void ApplyGrouping()
    {
        foreach (var row in _filtered)
            row.GroupLabel = GroupBy switch
            {
                GroupBy.Kind => row.KindLabel,
                GroupBy.Root => row.RootName,
                GroupBy.Folder => FolderLabel(row),
                _ => "",
            };
        Works = GroupBy switch
        {
            GroupBy.None => _filtered.ToList(),
            GroupBy.Kind => _filtered.OrderBy(r => Array.IndexOf(KindOrder, r.Kind)).ToList(),
            _ => _filtered.OrderBy(r => r.GroupLabel, NaturalStringComparer.Instance).ToList(),
        };
    }

    /// <summary>作品のある場所（ルート名＋親フォルダー）。日本語フォントでは \ が ¥ に見えるので › でつなぐ。</summary>
    private static string FolderLabel(WorkRow row) =>
        Path.GetDirectoryName(row.Work.SourcePath) is { Length: > 0 } parent
            ? row.RootName + " › " + parent.Replace(@"\", " › ")
            : row.RootName;

    /// <summary>同期で読み込む（画面書き出し用）。通常は ReloadAsync を使う。</summary>
    public void Reload() => Apply(LoadSnapshot());

    public async Task ReloadAsync() => Apply(await Task.Run(LoadSnapshot));

    private (IReadOnlyList<RootStatus>, IReadOnlyList<WorkSummary>) LoadSnapshot() => (_library.GetRoots(), _library.ListWorks());

    private void Apply((IReadOnlyList<RootStatus> Roots, IReadOnlyList<WorkSummary> Works) data)
    {
        _roots = data.Roots;
        _allWorks = data.Works;
        Roots.Clear();
        foreach (var root in _roots)
        {
            Roots.Add(new RootRow(root.Root.DisplayName, root.State switch
            {
                RootState.Offline => "オフライン",
                RootState.Missing => "見つからない",
                _ => "",
            }));
        }
        ApplyFilter();
    }

    private void ApplyFilter()
    {
        if (SelectedNav?.Filter is not { } filter)
            return;
        var rootNames = _roots.ToDictionary(r => r.Root.Id);
        var text = SearchText.Trim();
        Action<WorkRow>? request = _thumbnails is null ? null : row => _ = LoadThumbnailAsync(row);
        _filtered = _allWorks
            .Where(filter)
            .Select(w => rootNames.TryGetValue(w.RootId, out var root)
                ? new WorkRow(w, root.Root.DisplayName, root.State, request)
                : new WorkRow(w, "?", RootState.Offline))
            .Where(row => text.Length == 0 || row.Matches(text))
            .ToList();
        ApplyGrouping();
    }

    private string? RootPathOf(WorkRow row) =>
        _roots.FirstOrDefault(r => r.Root.Id == row.Work.RootId) is { State: RootState.Online, CurrentPath: { } path } ? path : null;

    /// <summary>表示された項目のサムネイルをバックグラウンドで作る（UI スレッドでデコードしない）。</summary>
    private async Task LoadThumbnailAsync(WorkRow row)
    {
        if (_thumbnails is null || RootPathOf(row) is not { } rootPath)
            return;
        await _thumbnailGate.WaitAsync();
        try
        {
            row.SetThumbnail(await Task.Run(() => _thumbnails.Load(row.Work, rootPath)));
        }
        finally
        {
            _thumbnailGate.Release();
        }
    }

    /// <summary>表示中の全項目のサムネイルを同期で読み込む（画面書き出し用）。</summary>
    public void LoadAllThumbnails()
    {
        if (_thumbnails is null)
            return;
        foreach (var row in Works)
            row.SetThumbnail(RootPathOf(row) is { } rootPath ? _thumbnails.Load(row.Work, rootPath) : null);
    }

    [RelayCommand]
    private void Select(WorkRow? row) => SelectedWork = row;

    [RelayCommand]
    private void ShowGrid() => IsGridView = true;

    [RelayCommand]
    private void ShowList() => IsGridView = false;

    /// <summary>右クリックメニューの「表示」。カードの大きさを選ぶとカード表示に戻す。</summary>
    [RelayCommand]
    private void SetCardSize(CardSize size)
    {
        CardSize = size;
        IsGridView = true;
    }

    [RelayCommand]
    private void SetGroupBy(GroupBy groupBy) => GroupBy = groupBy;

    /// <summary>グループ見出しのクリックで折りたたむ／開く。</summary>
    [RelayCommand]
    private void ToggleGroup(GroupHeaderRow? header)
    {
        if (header is null)
            return;
        if (!_collapsedGroups.Add(header.Label))
            _collapsedGroups.Remove(header.Label);
        BuildRows();
    }

    [RelayCommand(CanExecute = nameof(CanAddRoot))]
    private async Task AddRootAsync()
    {
        var folder = _dialogs.PickFolder("ライブラリに追加するフォルダー");
        if (folder is null)
            return;
        var result = await Task.Run(() => _library.AddRoot(folder));
        if (result.Error is not null)
        {
            StatusText = result.Error;
            return;
        }
        await ReloadAsync();
        await ScanAllCommand.ExecuteAsync(null);
    }

    private bool CanAddRoot() => !IsScanning;

    [RelayCommand(IncludeCancelCommand = true)]
    private async Task ScanAllAsync(CancellationToken cancellationToken)
    {
        IsScanning = true;
        try
        {
            var roots = await Task.Run(_library.GetRoots, cancellationToken);
            int works = 0, added = 0, missing = 0, issues = 0, skipped = 0;
            foreach (var root in roots)
            {
                var progress = new Progress<int>(count => StatusText = $"「{root.Root.DisplayName}」を走査中… {count:N0} ファイル");
                var summary = await Task.Run(() => _library.ScanRoot(root, progress, cancellationToken), cancellationToken);
                if (summary is null)
                {
                    skipped++;
                    continue;
                }
                works += summary.Works;
                added += summary.Added;
                missing += summary.Missing;
                issues += summary.Issues;
            }
            await ReloadAsync();
            StatusText = $"走査完了: 作品 {works:N0}（新規 {added:N0}、見つからない {missing:N0}）・問題 {issues:N0} 件"
                + (skipped > 0 ? $"・未接続のルート {skipped} 件は保留" : "");
        }
        catch (OperationCanceledException)
        {
            StatusText = "走査を中止しました（中止したルートの DB は変更していません）";
        }
        finally
        {
            IsScanning = false;
        }
    }

    [RelayCommand]
    private void Open(WorkRow? row)
    {
        if (!TryResolvePath(ref row, out var path))
            return;
        StatusText = _opener.Open(path) switch
        {
            OpenResult.Opened => $"「{row.Title}」を開きました",
            OpenResult.NotFound => $"「{row.Title}」が見つかりません。再走査してください",
            OpenResult.Blocked => "実行ファイルは「既定のアプリで開く」では開きません（ゲーム起動は今後対応）",
            _ => $"「{row.Title}」を開けませんでした",
        };
    }

    /// <summary>右クリックの「ファイルの場所を開く」。エクスプローラーで作品を選んだ状態にする（ファイルは開かない）。</summary>
    [RelayCommand]
    private void Reveal(WorkRow? row)
    {
        if (!TryResolvePath(ref row, out var path))
            return;
        StatusText = _opener.Reveal(path) switch
        {
            OpenResult.Opened => $"「{row.Title}」の場所を開きました",
            OpenResult.NotFound => $"「{row.Title}」が見つかりません。再走査してください",
            _ => $"「{row.Title}」の場所を開けませんでした",
        };
    }

    [RelayCommand]
    private void CopyPath(WorkRow? row)
    {
        if (TryResolvePath(ref row, out var path))
            Copy(path, "パス");
    }

    [RelayCommand]
    private void CopyTitle(WorkRow? row)
    {
        row ??= SelectedWork;
        if (row is not null)
            Copy(row.Title, "タイトル");
    }

    private void Copy(string text, string what) =>
        StatusText = _clipboard.SetText(text) ? $"{what}をコピーしました: {text}" : $"{what}をコピーできませんでした（クリップボードが使用中）";

    /// <summary>作品（null なら選択中の作品）の今のフルパス。ドライブが未接続なら状態欄に知らせて false。</summary>
    private bool TryResolvePath([NotNullWhen(true)] ref WorkRow? row, [NotNullWhen(true)] out string? path)
    {
        row ??= SelectedWork;
        path = row is null ? null : LibraryService.ResolveWorkPath(row.Work, _roots);
        if (row is not null && path is null)
            StatusText = $"「{row.Title}」のドライブが接続されていません";
        return path is not null;
    }
}
