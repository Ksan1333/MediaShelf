using System.ComponentModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace MediaShelf.App.ViewModels;

// ビューア・動画の「情報」の欄（v0.67.0。2026-11-04 ユーザー希望「ビュワーを開いたときにファイルの情報も見れるようにしてほしい
// （タグとかファイル名とかサイズとか作成日時とかそのほかも）」）。見ている作品（ActionWork）の情報を右に出す。
// 下の操作の帯の「情報」か I キーで出す・しまう。出しているかは覚えておく（settings.json の ShowWorkInfo）。
public sealed partial class ShellViewModel
{
    /// <summary>情報の欄を出す（ビューア・動画を開いているとき）。</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsWorkInfoVisible))]
    public partial bool ShowWorkInfo { get; set; }

    partial void OnShowWorkInfoChanged(bool value)
    {
        SaveSettings();
        if (value)
            RefreshWorkInfo();
    }

    public bool IsWorkInfoVisible => ShowWorkInfo && HasActionWork;

    /// <summary>作品の情報（ファイル名・場所・種類・容量・日時・作者…）。</summary>
    [ObservableProperty]
    public partial IReadOnlyList<InfoRow> WorkInfoRows { get; private set; } = [];

    /// <summary>今のページ・再生中のファイルの情報（ページのファイル名・画像の大きさ・長さ）。</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasPartInfo))]
    public partial IReadOnlyList<InfoRow> PartInfoRows { get; private set; } = [];

    public bool HasPartInfo => PartInfoRows.Count > 0;

    /// <summary>作品のタグ（情報の欄に札で出す）。</summary>
    public IReadOnlyList<string> WorkInfoTags => ActionWork?.Work.Tags ?? [];

    public bool HasWorkInfoTags => WorkInfoTags.Count > 0;

    [RelayCommand]
    private void ToggleWorkInfo() => ShowWorkInfo = !ShowWorkInfo;

    private int _workInfoLoad;
    private Task _workInfoTask = Task.CompletedTask;

    /// <summary>情報の読み込みが終わるまで待つ（テスト用）。</summary>
    public Task WhenWorkInfoLoaded() => _workInfoTask;

    /// <summary>見ている作品が変わった・作品の値（タグなど）が変わったときに作り直す。ファイルの日時は裏のスレッドで読む。</summary>
    private void RefreshWorkInfo()
    {
        OnPropertyChanged(nameof(IsWorkInfoVisible));
        OnPropertyChanged(nameof(WorkInfoTags));
        OnPropertyChanged(nameof(HasWorkInfoTags));
        RefreshPartInfo();
        var load = ++_workInfoLoad;
        if (!ShowWorkInfo || ActionWork is not { } row)
        {
            WorkInfoRows = [];
            return;
        }
        var fullPath = _library.FullPathOf(row.Work, _roots);
        WorkInfoRows = WorkInfo.Build(row, fullPath, null); // 日時は読めたら足す
        _workInfoTask = LoadStampAsync(row, fullPath, load);
    }

    private async Task LoadStampAsync(WorkRow row, string? fullPath, int load)
    {
        var stamp = await Task.Run(() => WorkInfo.ReadStamp(fullPath));
        if (load == _workInfoLoad)
            WorkInfoRows = WorkInfo.Build(row, fullPath, stamp);
    }

    /// <summary>ページ（ビューア）か再生中のファイル（動画）の行。</summary>
    private void RefreshPartInfo()
    {
        if (!ShowWorkInfo)
        {
            PartInfoRows = [];
            return;
        }
        if (IsVideoOpen && Player is { } player)
        {
            var rows = new List<InfoRow>();
            if (player.Items.Count > 1 && player.ItemTitle.Length > 0)
                rows.Add(new("再生中のファイル", player.ItemTitle));
            if (player.Duration > 0)
                rows.Add(new("長さ", PlayerViewModel.Clock(player.Duration)));
            PartInfoRows = rows;
            return;
        }
        PartInfoRows = WorkInfo.PageRows(Viewer);
    }

    partial void OnViewerChanged(ViewerViewModel? oldValue, ViewerViewModel? newValue)
    {
        if (oldValue is not null)
            oldValue.PropertyChanged -= OnViewerPropertyChanged;
        if (newValue is not null)
            newValue.PropertyChanged += OnViewerPropertyChanged;
        RefreshPartInfo();
    }

    private void OnViewerPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(ViewerViewModel.DisplayedPages) or nameof(ViewerViewModel.PageText))
            RefreshPartInfo();
    }
}
