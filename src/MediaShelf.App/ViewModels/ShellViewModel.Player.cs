using System.Data.Common;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using MediaShelf.App.Services;
using MediaShelf.Core.Catalog;
using MediaShelf.Core.Model;
using MediaShelf.Playback;

namespace MediaShelf.App.ViewModels;

// アプリ内で再生する（P2-3: 動画・音声。§5.4 / §5.6）。
// 再生は常に 1 つだけ（二重再生しない）: 新しく開くと、前の再生を止めて位置を保存してから始める。
// 動画は一覧の上に重ねたプレイヤーで、音声は画面下のミニプレイヤーで操作する（マンガを読んでいる間も続く）。
// 並べて表示（v0.27.0）: 動画を単クリックすると、一覧の右の欄でプレイヤーを出す（止めた状態で開き、押すと再生）。
// ダブルクリック・「動画だけ」で同じ再生のまま大きくし、Esc・「一覧に戻る」で並べて表示に戻る。
// v0.28.0: 「音だけにする」で同じ位置から音声のミニプレイヤーへ移り、「映像を出す」で戻す。設定で、作品の最後まで再生したら次の作品へ進む。
public sealed partial class ShellViewModel
{
    private readonly IMediaPlayerFactory? _players;
    private double _playerVolume = 100;
    private WorkRow? _playerWork;

    /// <summary>再生中のプレイヤー（なければ null）。</summary>
    [ObservableProperty]
    public partial PlayerViewModel? Player { get; private set; }

    /// <summary>動画のプレイヤーを出している（並べて表示・動画だけ）。</summary>
    public bool IsVideoOpen => Player is { IsVideo: true };

    /// <summary>動画のプレイヤーを並べて表示の欄に出している（v0.27.0）。</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsVideoFull), nameof(HasSplitPlayer), nameof(ShowDetailPane), nameof(IsMediaListVisible), nameof(IsNavVisible), nameof(ShowVideoPlayer))]
    public partial bool IsPlayerSplit { get; private set; }

    /// <summary>動画だけを出している（一覧の上に重ねる。サイドバーにはメディアの一覧）。</summary>
    public bool IsVideoFull => IsVideoOpen && !IsPlayerSplit;

    /// <summary>並べて表示の欄に動画を出している。</summary>
    public bool HasSplitPlayer => IsVideoOpen && IsPlayerSplit;

    /// <summary>
    /// 動画のプレイヤーを画面に出す。並べて表示で中身のシートを広げている間は隠す
    /// （映像のウィンドウの上には WPF の要素を重ねられないため。再生は続く）。
    /// </summary>
    public bool ShowVideoPlayer => IsVideoOpen && !(IsPlayerSplit && IsContentsOpen);

    /// <summary>音声のミニプレイヤーを画面の下に出している。</summary>
    public bool IsMiniPlayerVisible => Player is { IsVideo: false };

    /// <summary>映像を描くウィンドウ（画面の VideoHost が作る）。0 なら映像は出さない（テスト・画面書き出し）。</summary>
    public nint VideoWindow { get; set; }

    /// <summary>再生中の作品。</summary>
    public WorkRow? PlayingWork => _playerWork;

    partial void OnPlayerChanged(PlayerViewModel? value)
    {
        OnPropertyChanged(nameof(IsVideoOpen));
        OnPropertyChanged(nameof(IsVideoFull));
        OnPropertyChanged(nameof(HasSplitPlayer));
        OnPropertyChanged(nameof(ShowVideoPlayer));
        OnPropertyChanged(nameof(ShowDetailPane));
        OnPropertyChanged(nameof(IsMediaListVisible));
        OnPropertyChanged(nameof(IsNavVisible));
        OnPropertyChanged(nameof(IsMiniPlayerVisible));
        OnPropertyChanged(nameof(IsSheetVisible));
        OnPropertyChanged(nameof(PlayingWork));
        NotifyActionWork();
        UpdateViewerItems();
    }

    partial void OnIsPlayerSplitChanged(bool value)
    {
        if (Player is { } player)
            player.IsSplit = value;
        UpdateViewerItems();
    }

    /// <summary>並べて表示・動画だけで再生する動画か。</summary>
    private bool IsSplitVideo(WorkRow row) => row.Work.Kind == MediaKind.Video && CanPlay(row.Work) && RootPathOf(row) is not null;

    /// <summary>開く操作の番号（あとから始めた読み込みが先に済んだら、古い結果は捨てる）。</summary>
    private int _playerOpen;

    /// <summary>アプリ内で再生できる作品か（再生部品があるときだけ）。</summary>
    public bool CanPlay(WorkSummary work) => _players is not null && IsPlayable(work);

    public static bool IsPlayable(WorkSummary work) => work.Kind switch
    {
        MediaKind.Video => work.Unit == WorkUnit.Folder || FileClassifier.Classify(work.SourcePath) == FileCategory.Video,
        // 音声の ZIP は展開せずに中の曲を再生する
        MediaKind.Audio => work.Unit == WorkUnit.Folder || FileClassifier.Classify(work.SourcePath) is FileCategory.Audio or FileCategory.Archive,
        _ => false,
    };

    /// <summary>
    /// 作品の既定の曲の一覧を再生する。fromStart でなければ続きから。split なら並べて表示の欄に、止めた状態で出す（v0.27.0）。
    /// 並べて表示の同じ動画をダブルクリックしたら、読み直さずに動画だけにして再生する。
    /// play なら並べて表示でも止めずに再生する（次の作品へ自動で進んだとき）。audioOnly なら動画も音だけで再生する。
    /// </summary>
    private async Task OpenPlayerAsync(WorkRow row, bool fromStart = false, bool split = false, bool play = false, bool audioOnly = false)
    {
        var work = row.Work;
        if (!split && !fromStart && Player is { IsVideo: true } open && _playerWork?.Work.Id == work.Id)
        {
            IsPlayerSplit = false;
            open.Resume();
            return;
        }
        await _variantSave;
        var roots = _roots;
        var request = ++_playerOpen;
        var (items, progress, error) = await Task.Run(() =>
        {
            var (list, reason) = _library.OpenPlaylist(work, roots);
            return (list, list is null ? null : _library.GetProgress(work), reason);
        });
        if (request != _playerOpen || (split && !IsSplitMode))
            return; // あとから別の作品を開いた・読み込み中に並べて表示を閉じた
        if (items is null)
        {
            StatusText = $"「{row.Title}」を再生できません: {error}";
            return;
        }

        var index = fromStart ? 0 : Math.Clamp(progress?.Page ?? 0, 0, items.Count - 1);
        var start = fromStart ? 0 : (progress?.PositionMs ?? 0) / 1000.0;
        if (!StartPlayer(row, items, index, start, i => i, split && !audioOnly, paused: split && !play && !audioOnly, audioOnly: audioOnly))
            return;
        StatusText = split && !play ? $"「{row.Title}」を並べて表示しました（再生: Space・▶。動画だけ: ダブルクリック）"
            : start > 0 || index > 0
            ? $"「{row.Title}」を{(items.Count > 1 ? $" {index + 1} 曲目の" : "")} {PlayerViewModel.Clock(start)} から再生します（続きから）"
            : $"「{row.Title}」を再生します";
    }

    /// <summary>
    /// プレイヤーを作って再生を始める。resumeIndex は、この曲の一覧の何番目かを続きからの何曲目（作品の既定の一覧での番号）に直す
    /// （中身の画面でフォルダーの曲だけを流すとき。既定の一覧にない曲なら null で、位置は保存しない）。
    /// </summary>
    private bool StartPlayer(WorkRow row, IReadOnlyList<PlaylistItem> items, int index, double start, Func<int, int?> resumeIndex, bool split = false,
        bool paused = false, bool audioOnly = false)
    {
        var work = row.Work;
        StopPlayer(); // 二重再生しない
        var isVideo = work.Kind == MediaKind.Video && !audioOnly;
        split &= isVideo;
        IMediaPlayer media;
        try
        {
            media = _players!.Create(new PlayerOptions(isVideo ? VideoWindow : 0, VideoEnabled: isVideo, Volume: _playerVolume));
        }
        catch (PlaybackException ex)
        {
            StatusText = $"「{row.Title}」を再生できません: {ex.Message}";
            return false;
        }
        var player = new PlayerViewModel(media, row.Title, items, isVideo, index, start, startPaused: paused) { Work = row, IsSplit = split, StopAtItemEnd = _sleepAtItemEnd };
        player.PlaylistFinished += () =>
        {
            if (AutoNextWork)
                _ = OpenNeighborAsync(+1, auto: true);
        };
        player.StoppedAtItemEnd += OnSleptAtItemEnd;
        player.VideoToggleRequested += () => SwitchVideo(player);
        player.ProgressChanged += (i, seconds) => SaveResume(work, resumeIndex(i), seconds);
        player.WorkRequested += delta => _ = OpenNeighborAsync(delta);
        player.VolumeChanged += volume =>
        {
            _playerVolume = volume;
            SaveSettings();
        };
        player.CloseRequested += ClosePlayer;
        player.SplitToggleRequested += () =>
        {
            if (IsPlayerSplit)
            {
                IsPlayerSplit = false;
                return;
            }
            IsSplitMode = true;
            IsPlayerSplit = true;
            SelectPlaying();
        };
        player.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(PlayerViewModel.Index))
                MarkPlayingInContents();
        };
        _playerWork = row;
        _resumeIndex = resumeIndex;
        if (split)
            DisposeViewer(); // 並べて表示の欄は 1 つ
        IsPlayerSplit = split;
        Player = player;
        if (split)
            SelectPlaying();
        SaveResume(work, resumeIndex(index), start); // 最後に開いた日時も残す
        MarkPlayingInContents();
        return true;
    }

    private Func<int, int?> _resumeIndex = i => i;

    /// <summary>続きからを保存する。既定の一覧にない曲（null）は位置を保存せず、最後に開いた日時だけを残す。</summary>
    private void SaveResume(WorkSummary work, int? index, double seconds)
    {
        if (index is { } i)
        {
            SavePlayback(work, i, seconds);
            return;
        }
        _progressSave = _progressSave.ContinueWith(_ =>
        {
            try
            {
                var saved = _library.GetProgress(work);
                _library.SaveProgress(work, saved?.Page ?? 0, saved?.PositionMs ?? 0);
            }
            catch (DbException)
            {
                // 保存できなくても再生は続ける
            }
        }, TaskScheduler.Default);
    }

    /// <summary>
    /// 「音だけにする」「映像を出す」（v0.28.0）: 同じ曲の一覧・曲・位置のまま、映像を出さずに／出して再生し直す。止めていたら止めたまま。
    /// 映像を出すと動画だけで出す。
    /// </summary>
    private void SwitchVideo(PlayerViewModel player)
    {
        if (!ReferenceEquals(player, Player) || _playerWork is not { } row || row.Work.Kind != MediaKind.Video)
            return;
        var (items, index, seconds, paused, resumeIndex) = (player.Items, player.Index, player.Position, player.IsPaused, _resumeIndex);
        var audioOnly = player.IsVideo;
        if (!StartPlayer(row, items, index, seconds, resumeIndex, paused: paused, audioOnly: audioOnly))
            return;
        StatusText = audioOnly ? $"「{row.Title}」を音だけで再生します（ミニプレイヤーの「映像を出す」で戻せます）" : $"「{row.Title}」の映像を出しました";
    }

    /// <summary>次の話・前の話: 一覧で前後にある同じ種類の作品を再生する。auto なら作品の最後まで再生して自動で進んだ（並べて表示でも再生する）。</summary>
    private async Task OpenNeighborAsync(int delta, bool auto = false)
    {
        if (_playerWork is not { } current)
            return;
        var kind = current.Work.Kind;
        var works = Works.Where(r => r.Work.Kind == kind && CanPlay(r.Work)).ToList();
        var index = works.FindIndex(r => r.Work.Id == current.Work.Id) + delta;
        if (index < 0 || index >= works.Count)
        {
            StatusText = delta > 0 ? "一覧の最後の作品です" : "一覧の最初の作品です";
            return;
        }
        if (auto)
            StatusText = $"次の作品「{works[index].Title}」へ進みます";
        // 動画を音だけで聞いていたら、次の作品も音だけ
        await OpenPlayerAsync(works[index], split: IsPlayerSplit && IsVideoOpen, play: auto, audioOnly: Player is { IsVideo: false } && kind == MediaKind.Video);
    }

    /// <summary>並べて表示の動画を一覧でも選ぶ（並べて表示は作り直さない）。動画だけのときはサイドバーの一覧で選ぶ。</summary>
    private void SelectPlaying()
    {
        if (_playerWork is not { } row)
            return;
        _syncingSelection = true;
        try
        {
            if (IsVideoFull)
                ViewerCurrent = row;
            else if (IsPlayerSplit && Works.Contains(row) && !ReferenceEquals(SelectedItem, row))
                SelectedItem = row;
        }
        finally
        {
            _syncingSelection = false;
        }
    }

    /// <summary>
    /// 再生を止めて閉じる。位置を保存し、再生していた作品を一覧で選ぶ。
    /// 並べて表示から動画だけにしていたなら、再生したまま並べて表示に戻る。並べて表示の「閉じる」は並べて表示を閉じる。
    /// </summary>
    [RelayCommand]
    private void ClosePlayer()
    {
        if (Player is { IsVideo: true } && IsSplitMode && IsGalleryPage)
        {
            if (IsPlayerSplit)
            {
                CloseSplit();
                return;
            }
            IsPlayerSplit = true;
            SelectPlaying();
            return;
        }
        var last = _playerWork;
        StopPlayer();
        if (last is not null && Works.Contains(last))
            SelectedItem = last;
    }

    /// <summary>アプリの終了時: 再生を止めて位置を保存し、保存が終わるまで待つ。</summary>
    public void StopPlaybackForExit()
    {
        StopPlayer();
        _progressSave.Wait(TimeSpan.FromSeconds(5));
    }

    private void StopPlayer()
    {
        if (Player is not { } player)
            return;
        if (_playerWork is { } row)
        {
            var (index, seconds) = player.ResumePoint;
            SaveResume(row.Work, _resumeIndex(index), seconds);
        }
        player.Dispose();
        ++_playerOpen;
        _playerWork = null;
        IsPlayerSplit = false;
        Player = null;
        if (Viewer is null && ViewerCurrent is not null)
        {
            _syncingSelection = true;
            try
            {
                ViewerCurrent = null;
            }
            finally
            {
                _syncingSelection = false;
            }
        }
        _resumeIndex = i => i;
        MarkPlayingInContents();
    }

    /// <summary>続きからの位置（何曲目・何秒）を裏で保存する。</summary>
    private void SavePlayback(WorkSummary work, int index, double seconds)
    {
        var milliseconds = (long)Math.Round(Math.Max(0, seconds) * 1000);
        _progressSave = _progressSave.ContinueWith(_ =>
        {
            try
            {
                _library.SaveProgress(work, index, milliseconds);
            }
            catch (DbException)
            {
                // 保存できなくても再生は続ける（次の知らせで再び保存する）
            }
        }, TaskScheduler.Default);
    }
}
