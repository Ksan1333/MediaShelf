using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using MediaShelf.App.Services;
using MediaShelf.Core.Catalog;
using MediaShelf.Core.Model;
using MediaShelf.Core.Platform;

namespace MediaShelf.App.ViewModels;

/// <summary>ナビゲーションの項目。Filter が null の項目は未実装（選べない）。</summary>
public sealed record NavItem(string Label, Func<WorkSummary, bool>? Filter, bool StartsGroup = false)
{
    public bool IsEnabled => Filter is not null;
}

public sealed record RootRow(string Name, string StateLabel);

public sealed partial class ShellViewModel : ObservableObject
{
    private readonly LibraryService _library;
    private readonly IFileOpener _opener;
    private readonly IDialogService _dialogs;
    private IReadOnlyList<WorkSummary> _allWorks = [];
    private IReadOnlyList<RootStatus> _roots = [];

    public ShellViewModel(LibraryService library, IFileOpener opener, IDialogService dialogs)
    {
        _library = library;
        _opener = opener;
        _dialogs = dialogs;
        NavItems =
        [
            new("すべて", _ => true),
            new("動画", w => w.Kind == MediaKind.Video),
            new("マンガ", w => w.Kind == MediaKind.Manga),
            new("音声", w => w.Kind == MediaKind.Audio),
            new("ゲーム", w => w.Kind == MediaKind.Game),
            new("画像", w => w.Kind is MediaKind.Image or MediaKind.Photo),
            new("要確認", w => w.NeedsReview || w.Kind == MediaKind.Mixed),
            new("ホーム", null, StartsGroup: true),
            new("アニメ", null),
            new("受信箱", null),
            new("棚", null),
            new("整理", null),
            new("ガイド", null),
            new("設定", null),
        ];
        SearchText = "";
        Works = [];
        SelectedNav = NavItems[0];
        StatusText = "フォルダーを追加すると作品を読み込みます";
    }

    public IReadOnlyList<NavItem> NavItems { get; }

    public ObservableCollection<RootRow> Roots { get; } = [];

    [ObservableProperty]
    public partial NavItem SelectedNav { get; set; }

    [ObservableProperty]
    public partial string SearchText { get; set; }

    [ObservableProperty]
    public partial IReadOnlyList<WorkRow> Works { get; private set; }

    [ObservableProperty]
    public partial WorkRow? SelectedWork { get; set; }

    [ObservableProperty]
    public partial string StatusText { get; set; }

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(AddRootCommand))]
    public partial bool IsScanning { get; private set; }

    public bool IsEmpty => Works.Count == 0;

    public string EmptyMessage => _allWorks.Count == 0
        ? "まだ作品が登録されていません。「フォルダーを追加」から登録してください。"
        : "条件に合う作品はありません。";

    partial void OnSelectedNavChanged(NavItem value) => ApplyFilter();

    partial void OnSearchTextChanged(string value) => ApplyFilter();

    partial void OnWorksChanged(IReadOnlyList<WorkRow> value)
    {
        OnPropertyChanged(nameof(IsEmpty));
        OnPropertyChanged(nameof(EmptyMessage));
    }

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
        Works = _allWorks
            .Where(filter)
            .Where(w => text.Length == 0 || w.Title.Contains(text, StringComparison.CurrentCultureIgnoreCase))
            .Select(w => rootNames.TryGetValue(w.RootId, out var root)
                ? new WorkRow(w, root.Root.DisplayName, root.State)
                : new WorkRow(w, "?", RootState.Offline))
            .ToList();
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
        row ??= SelectedWork;
        if (row is null)
            return;
        var path = LibraryService.ResolveWorkPath(row.Work, _roots);
        if (path is null)
        {
            StatusText = $"「{row.Title}」のドライブが接続されていません";
            return;
        }
        StatusText = _opener.Open(path) switch
        {
            OpenResult.Opened => $"「{row.Title}」を開きました",
            OpenResult.NotFound => $"「{row.Title}」が見つかりません。再走査してください",
            OpenResult.Blocked => "実行ファイルは「既定のアプリで開く」では開きません（ゲーム起動は今後対応）",
            _ => $"「{row.Title}」を開けませんでした",
        };
    }
}
