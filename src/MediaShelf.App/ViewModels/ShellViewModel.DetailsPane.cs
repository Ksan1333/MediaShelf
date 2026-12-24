using System.ComponentModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using MediaShelf.App.Services;
using MediaShelf.Core.Model;

namespace MediaShelf.App.ViewModels;

// ---- 詳細ペイン（2026-11-22 ユーザー希望「整理の 5: 詳細ペイン（選んだ作品の情報とプレビューを右に出しっぱなし）」）----
// エクスプローラーの詳細ウィンドウと同じく、ギャラリーの右に選んだ作品の絵と情報（ファイル名・場所・種類・容量・日時・作者・評価…）を出したままにする。
// 画像は EXIF（カメラ・撮影日時・大きさ。閲覧の 1）も出す。Alt+Shift+P か一覧の右クリックの「詳細ペイン」で出す・しまう（settings.json の ShowDetailsPane）。
// 新着の整理の右の欄を出しているときは、そちらを出す（同じ場所）。
public sealed partial class ShellViewModel
{
    /// <summary>詳細ペインを出すか（設定に覚える）。</summary>
    [ObservableProperty]
    public partial bool DetailsPaneOn { get; set; }

    partial void OnDetailsPaneOnChanged(bool value)
    {
        SaveSettings();
        RefreshDetails();
    }

    [RelayCommand]
    private void ToggleDetailsPane()
    {
        if (GalleryPage is not { } page)
            DetailsPaneOn = !DetailsPaneOn;
        else if (page.HasDetails)
            page.ToggleDetails();
    }

    /// <summary>詳細ペインに出す作品（1 件だけ選んでいるとき）。</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasDetailsWork), nameof(HasNoDetailsWork))]
    public partial WorkRow? DetailsWork { get; private set; }

    public bool HasDetailsWork => DetailsWork is not null;
    public bool HasNoDetailsWork => DetailsWork is null;

    /// <summary>作品の情報の行（ファイルの日時・画像の情報は裏で読んで足す）。</summary>
    [ObservableProperty]
    public partial IReadOnlyList<InfoRow> DetailsRows { get; private set; } = [];

    /// <summary>作品を選んでいないとき・複数選んでいるときの文字。</summary>
    [ObservableProperty]
    public partial string DetailsEmptyText { get; private set; } = "作品を選ぶと、ここに情報を出します。";

    private int _detailsLoad;
    private Task _detailsTask = Task.CompletedTask;

    /// <summary>詳細ペインの読み込みが終わるまで待つ（テスト用）。</summary>
    public Task WhenDetailsLoaded() => _detailsTask;

    /// <summary>選んだ作品が変わった・作品の値が変わった: 詳細ペインを作り直す。</summary>
    private void RefreshDetails()
    {
        var load = ++_detailsLoad;
        var row = DetailsPaneOn && !IsMultiSelected ? SelectedWork : null;
        if (!ReferenceEquals(row, DetailsWork))
        {
            if (DetailsWork is { } old)
                old.PropertyChanged -= OnDetailsWorkChanged;
            if (row is not null)
                row.PropertyChanged += OnDetailsWorkChanged;
            DetailsWork = row;
        }
        if (!DetailsPaneOn)
        {
            DetailsRows = [];
            return;
        }
        if (row is null)
        {
            DetailsRows = [];
            DetailsEmptyText = IsMultiSelected
                ? $"{SelectionCount:N0} 件を選択中（{FormatBytes(SelectedWorks.Sum(w => w.Work.SizeBytes))}）"
                : "作品を選ぶと、ここに情報を出します。";
            return;
        }
        var fullPath = IsLoose(row.Work) ? row.Work.SourcePath : _library.FullPathOf(row.Work, _roots);
        DetailsRows = WorkInfo.Build(row, fullPath, null);
        _detailsTask = LoadDetailsAsync(row, fullPath, load);
    }

    private async Task LoadDetailsAsync(WorkRow row, string? fullPath, int load)
    {
        var image = row.Work.Unit == WorkUnit.File && row.Kind is MediaKind.Image;
        var (stamp, details) = await Task.Run<(FileStamp?, IReadOnlyList<InfoRow>)>(() =>
            load != Volatile.Read(ref _detailsLoad) ? default : (WorkInfo.ReadStamp(fullPath), image ? ImageDetails.Read(fullPath) : [])); // 矢印キーで通り過ぎた作品は読まない
        if (load != _detailsLoad)
            return;
        DetailsRows = [.. WorkInfo.Build(row, fullPath, stamp), .. details];
    }

    /// <summary>出している作品の値（評価・タグなど）が変わったら出し直す（行は同じまま中身だけ差し替わる。WorkRow.Replace）。</summary>
    private void OnDetailsWorkChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (string.IsNullOrEmpty(e.PropertyName) && ReferenceEquals(sender, DetailsWork))
            RefreshDetails();
    }

    private static string FormatBytes(long bytes) => bytes switch
    {
        // 丸めて 1024 になるものは、次の単位で出す（1023.99 KB → 1.0 MB）
        >= (long)(1023.95 * (1 << 20)) => $"{bytes / (double)(1L << 30):0.0} GB",
        >= (long)(1023.5 * (1 << 10)) => $"{bytes / (double)(1L << 20):0.0} MB",
        >= 1L << 10 => $"{bytes / 1024.0:0} KB",
        _ => $"{bytes} バイト",
    };
}
