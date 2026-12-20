using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using MediaShelf.App.Services;
using MediaShelf.Core.Catalog;
using MediaShelf.Core.Model;

namespace MediaShelf.App.ViewModels;

// 作品の中身の画面（2026-10-29 ユーザー希望: DLsite のような構成のメニュー）。音声の作品の中のフォルダー・ファイルを木で見せ、
// 曲を選ぶとそのフォルダーの曲だけを流す。ZIP は展開しない。
// 画面の下から引き出すシート（2026-10-29 ユーザー希望: 取っ手を引っ張ると下から出て、しまうと再生バーになる）。
// 広げたシート = 中身の画面、しまったシート = ミニプレイヤー。再生していなければ、しまうと消える。
public sealed partial class ShellViewModel
{
    [ObservableProperty]
    public partial WorkContentsViewModel? Contents { get; private set; }

    /// <summary>シートを広げて中身の画面を出している。</summary>
    [ObservableProperty]
    public partial bool IsSheetExpanded { get; private set; }

    public bool IsContentsOpen => Contents is not null && IsSheetExpanded;

    /// <summary>シート（中身の画面かミニプレイヤー）を画面の下に出している。</summary>
    public bool IsSheetVisible => IsSheetExpanded || IsMiniPlayerVisible;

    partial void OnContentsChanged(WorkContentsViewModel? oldValue, WorkContentsViewModel? newValue)
    {
        oldValue?.IsShown = false;
        newValue?.IsShown = true;
        OnPropertyChanged(nameof(IsContentsOpen));
        OnPropertyChanged(nameof(ShowVideoPlayer));
        OnPropertyChanged(nameof(ShowMiniPlayerBar));
    }

    partial void OnIsSheetExpandedChanged(bool value)
    {
        OnPropertyChanged(nameof(IsContentsOpen));
        OnPropertyChanged(nameof(ShowVideoPlayer));
        OnPropertyChanged(nameof(IsSheetVisible));
        OnPropertyChanged(nameof(ShowMiniPlayerBar));
    }

    public static bool HasContents(WorkSummary work) => work.Kind == MediaKind.Audio && IsPlayable(work);

    /// <summary>取っ手を押した: 広げていればしまい、しまっていれば再生中の作品の中身を広げる。</summary>
    [RelayCommand]
    private async Task ToggleContentsAsync()
    {
        if (IsSheetExpanded)
            CloseContents();
        else
            await ExpandSheetAsync();
    }

    /// <summary>シートを広げる（取っ手を引き上げた）。再生中の作品の中身を出す（読み込み済みならそのまま）。</summary>
    [RelayCommand]
    private async Task ExpandSheetAsync()
    {
        if (_playerWork is not { } row)
            return;
        if (Contents?.Work.Work.Id == row.Work.Id || await LoadContentsAsync(row))
            IsSheetExpanded = true;
    }

    /// <summary>取っ手を引き始めた: 広げる前に、再生中の作品の中身を読んでおく（まだ広げない）。</summary>
    public Task PrepareSheetAsync() =>
        _playerWork is { } row && Contents?.Work.Work.Id != row.Work.Id ? LoadContentsAsync(row) : Task.CompletedTask;

    /// <summary>作品の中身（音声のメニュー）を広げる。開いた直後の音声と、右クリックの「中身を表示」。まだ再生しない。</summary>
    [RelayCommand]
    private async Task ShowContentsAsync(WorkRow? row)
    {
        if (row is null && SelectedItem is WorkRow selected)
            row = selected;
        if (row is null || !HasContents(row.Work))
            return;
        using var loading = BeginLoading($"「{row.Title}」の中身を読み込んでいます…");
        if (await LoadContentsAsync(row))
            IsSheetExpanded = true;
    }

    /// <summary>
    /// 一覧の右クリックの「中身を表示」（2026-11-22）。ギャラリーと並べた左のギャラリーからは、ビューアの帯の「中身を表示」と同じく、
    /// 見ているビューア・動画を閉じてから出す。作品を開いて出す音声のメニュー（ShowContentsAsync）では閉じない（「続きから再生」を押すまで今の再生を続ける）。
    /// </summary>
    [RelayCommand]
    private async Task ShowListContentsAsync(WorkRow? row)
    {
        row ??= SelectedItem as WorkRow;
        if (row is null || !HasContents(row.Work))
            return;
        if (IsBesideViewer)
        {
            ClearPicks();
            CloseViewed();
        }
        await ShowContentsAsync(row);
    }

    private async Task<bool> LoadContentsAsync(WorkRow row)
    {
        if (await BuildContentsAsync(row) is not { } contents)
            return false;
        contents.CloseRequested += CloseContents;
        Contents = contents;
        MarkPlayingInContents();
        _ = contents.LoadJacketAsync();
        return true;
    }

    private async Task<WorkContentsViewModel?> BuildContentsAsync(WorkRow row)
    {
        var work = row.Work;
        var roots = _roots;
        var (entries, error, progress, playlist, preferred) = await Task.Run(() =>
        {
            var (list, reason) = _library.ListContents(work, roots);
            return (list, reason, list is null ? null : _library.GetProgress(work), list is null ? null : _library.OpenPlaylist(work, roots).Items,
                list is null ? null : _library.GetPreferredVariant(work));
        });
        if (entries is null)
        {
            StatusText = $"「{row.Title}」の中身を表示できません: {error}";
            return null;
        }
        var contents = new WorkContentsViewModel(row, entries) { ResumeText = ResumeText(progress, playlist), PreferredVariant = preferred };
        contents.DefaultVariantRequested += variant =>
        {
            _variantSave = Task.Run(() => _library.SetPreferredVariant(work, variant));
            StatusText = $"「{row.Title}」は「{variant}」を既定の版にしました（続きから再生・最初から再生で流します）";
        };
        contents.PlayRequested += (items, index) => _ = PlayFromContentsAsync(row, items, index);
        contents.PlayWorkRequested += fromStart => _ = OpenPlayerAsync(row, fromStart);
        return contents;
    }

    /// <summary>シートをしまう（取っ手を押し下げた・×・Esc）。再生中なら再生バーに戻り、再生は続く。</summary>
    [RelayCommand]
    private void CloseContents()
    {
        IsSheetExpanded = false;
        // 別の作品を再生中なら、その作品以外の中身は残さない（次に広げたときは再生中の作品の中身を出す）
        if (Contents is { } contents && _playerWork is { } playing && contents.Work.Work.Id != playing.Work.Id)
            Contents = null;
    }

    /// <summary>「続きから再生」に添える文（「2 曲目 0:05 から」）。続きがなければ null（ボタンは「再生」だけ）。</summary>
    private static string? ResumeText(WorkProgress? progress, IReadOnlyList<PlaylistItem>? playlist)
    {
        if (progress is null || playlist is not { Count: > 0 })
            return null;
        var index = Math.Clamp(progress.Page ?? 0, 0, playlist.Count - 1);
        var seconds = (progress.PositionMs ?? 0) / 1000.0;
        if (index == 0 && seconds < 1)
            return null;
        return $"{playlist[index].Name}（{index + 1} 曲目）の {PlayerViewModel.Clock(seconds)} から";
    }

    /// <summary>中身の画面で選んだ曲を流す。続きからの番号は、作品の既定の曲の一覧での番号に直す。</summary>
    private async Task PlayFromContentsAsync(WorkRow row, IReadOnlyList<PlaylistItem> items, int index)
    {
        if (_players is null || items.Count == 0)
            return;
        var roots = _roots;
        var (defaults, _) = await Task.Run(() => _library.OpenPlaylist(row.Work, roots));
        var lookup = (defaults ?? []).Select((item, i) => (item.Path, i))
            .ToDictionary(x => x.Path, x => x.i, StringComparer.OrdinalIgnoreCase);
        if (StartPlayer(row, items, index, 0, i => lookup.TryGetValue(items[i].Path, out var at) ? at : null))
            StatusText = $"「{row.Title}」の {items[index].Title} を再生します";
    }

    /// <summary>既定の版の保存（再生を始める前に待つ）。</summary>
    private Task _variantSave = Task.CompletedTask;

    private void MarkPlayingInContents()
    {
        if (Contents is { } contents)
        {
            var same = Player is { IsVideo: false } && _playerWork?.Work.Id == contents.Work.Work.Id;
            var playing = same && Player!.Items.Count > 0 ? Player.Items[Player.Index].Path : null;
            contents.MarkCurrent(playing);
            contents.NowPlaying = same ? Player : null; // 再生の画面の左に再生の操作を出す（2026-11-12）
        }
        OnPropertyChanged(nameof(ShowMiniPlayerBar));
    }
}
