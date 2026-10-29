using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using MediaShelf.App.Services;
using MediaShelf.Core.Catalog;
using MediaShelf.Core.Model;

namespace MediaShelf.App.ViewModels;

// 作品の中身の画面（2026-10-29 ユーザー希望: DLsite のような構成のメニュー）。音声の作品の中のフォルダー・ファイルを木で見せ、
// 曲を選ぶとそのフォルダーの曲だけを流す。ミニプレイヤーの「広げる」と、右クリックの「中身を表示」から開く。ZIP は展開しない。
public sealed partial class ShellViewModel
{
    [ObservableProperty]
    public partial WorkContentsViewModel? Contents { get; private set; }

    public bool IsContentsOpen => Contents is not null;

    partial void OnContentsChanged(WorkContentsViewModel? value) => OnPropertyChanged(nameof(IsContentsOpen));

    public static bool HasContents(WorkSummary work) => work.Kind == MediaKind.Audio && IsPlayable(work);

    /// <summary>ミニプレイヤーの「広げる」: 再生中の作品の中身を出す（出していれば閉じる）。</summary>
    [RelayCommand]
    private async Task ToggleContentsAsync()
    {
        if (Contents is not null)
            CloseContents();
        else if (_playerWork is { } row)
            await ShowContentsAsync(row);
    }

    [RelayCommand]
    private async Task ShowContentsAsync(WorkRow? row)
    {
        if (row is null && SelectedItem is WorkRow selected)
            row = selected;
        if (row is null || !HasContents(row.Work))
            return;
        var work = row.Work;
        var roots = _roots;
        var (entries, error, progress, playlist) = await Task.Run(() =>
        {
            var (list, reason) = _library.ListContents(work, roots);
            return (list, reason, list is null ? null : _library.GetProgress(work), list is null ? null : _library.OpenPlaylist(work, roots).Items);
        });
        if (entries is null)
        {
            StatusText = $"「{row.Title}」の中身を表示できません: {error}";
            return;
        }
        var contents = new WorkContentsViewModel(row, entries) { ResumeText = ResumeText(progress, playlist) };
        contents.PlayRequested += (items, index) => _ = PlayFromContentsAsync(row, items, index);
        contents.PlayWorkRequested += fromStart => _ = OpenPlayerAsync(row, fromStart);
        contents.CloseRequested += CloseContents;
        Contents = contents;
        MarkPlayingInContents();
    }

    [RelayCommand]
    private void CloseContents() => Contents = null;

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

    private void MarkPlayingInContents()
    {
        if (Contents is not { } contents)
            return;
        var playing = Player is { } player && _playerWork?.Work.Id == contents.Work.Work.Id && player.Items.Count > 0
            ? player.Items[player.Index].Path
            : null;
        contents.MarkCurrent(playing);
    }
}
