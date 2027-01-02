using System.Data.Common;
using System.Diagnostics;
using System.IO;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using MediaShelf.App.Collect.Downloads;
using MediaShelf.App.Services;
using MediaShelf.Core.Catalog;
using MediaShelf.Core.Features;
using MediaShelf.Core.Model;
using MediaShelf.Playback;

namespace MediaShelf.App.ViewModels;

// アプリ内で再生する（P2-3: 動画・音声。§5.4 / §5.6）。
// 再生は常に 1 つだけ（二重再生しない）: 新しく開くと、前の再生を止めて位置を保存してから始める。
// 動画は一覧の上に重ねたプレイヤーで、音声は画面下のミニプレイヤーで操作する（マンガを読んでいる間も続く）。
// 並べて表示（v0.27.0）: 動画を単クリックすると、一覧の右の欄でプレイヤーを出す（止めた状態で開き、押すと再生）。
// ダブルクリック・「動画だけ」で同じ再生のまま大きくし、Esc・「一覧に戻る」で並べて表示に戻る。
// v0.28.0: 設定で、作品の最後まで再生したら次の作品へ進む（§5.4 の自動連続再生。既定はしない）。
public sealed partial class ShellViewModel
{
    private readonly IMediaPlayerFactory? _players;
    private SavedVolume _playerVolume = new();
    private WorkRow? _playerWork;

    /// <summary>再生中のプレイヤー（なければ null）。</summary>
    [ObservableProperty]
    public partial PlayerViewModel? Player { get; private set; }

    /// <summary>動画のプレイヤーを出している（一覧の上に重ねる。サイドバーにはメディアの一覧）。</summary>
    public bool IsVideoOpen => Player is { IsVideo: true } && ReferenceEquals(_playerTab, _activeTab);

    /// <summary>動画を開いたまま、ほかのタブに移っている（流したままにし、画面の下の再生バーで操作する）。</summary>
    public bool IsVideoAway => Player is { IsVideo: true } && !ReferenceEquals(_playerTab, _activeTab);

    /// <summary>動画を流している（ほかのタブに移っていても）。この間は、裏の作業にディスクを使わせない。</summary>
    public bool IsPlayingVideo => Player is { IsVideo: true };

    /// <summary>動画が進んでいる（一時停止・終わりでない）。この間は、裏の作業をファイルの途中でも止める。</summary>
    public bool IsWatchingVideo => Player is { IsVideo: true, IsPaused: false, IsFinished: false, Error: null };

    /// <summary>再生を始めたタブ。</summary>
    private ScreenTab? _playerTab;

    /// <summary>動画だけを出している（v0.35.0 で並べて表示を外したので IsVideoOpen と同じ）。</summary>
    public bool IsVideoFull => IsVideoOpen;

    /// <summary>動画のプレイヤーを画面に出す（編集・音声の画面を重ねている間は隠す。映像の窓は、何を重ねても上に出る）。</summary>
    public bool ShowVideoPlayer => IsVideoOpen && !IsEditorShown && !IsContentsOpen;

    /// <summary>音声のミニプレイヤーを画面の下に出している。</summary>
    public bool IsMiniPlayerVisible => Player is { IsVideo: false };

    /// <summary>画面の下の再生バーを出す（流している作品の音声の画面では、その画面の操作の段があるので出さない）。</summary>
    public bool ShowMiniPlayerBar => IsVideoAway || IsMiniPlayerVisible && !IsPlayingShown || IsVideoOpen && IsContentsOpen;

    /// <summary>映像を描くウィンドウ（画面の VideoHost が作る）。0 なら映像は出さない（テスト・画面書き出し）。</summary>
    public nint VideoWindow { get; set; }

    /// <summary>作品の最後まで再生したら次の作品へ進む（既定は進まない）。v0.65.0: 変えるのは再生バーの「自動で次へ」（PlayerViewModel.AutoNextWork と同じ値）。</summary>
    [ObservableProperty]
    public partial bool AutoNextWork { get; set; }

    partial void OnAutoNextWorkChanged(bool value)
    {
        if (Player is { } player)
            player.AutoNextWork = value;
        SaveSettings();
    }

    /// <summary>再生中の作品。</summary>
    public WorkRow? PlayingWork => _playerWork;

    partial void OnPlayerChanged(PlayerViewModel? value)
    {
        if (value is null)
            RefreshStats();
            RefreshRecommend(); // 見終わったものを外す・続きの位置を出し直す
        if (value is not { IsVideo: true })
            ResumeWatchedChanges(); // 2026-11-22: 見ている間に待たせたファイルの変更を反映する
        NotifyVideoShown();
        TellJobConditions();
    }

    /// <summary>動画を出す・しまう（開いた・閉じた・タブを移った）。</summary>
    private void NotifyVideoShown()
    {
        OnPropertyChanged(nameof(IsVideoOpen));
        OnPropertyChanged(nameof(IsVideoFull));
        OnPropertyChanged(nameof(ShowVideoPlayer));
        OnPropertyChanged(nameof(IsMediaListVisible));
        OnPropertyChanged(nameof(IsNavVisible));
        OnPropertyChanged(nameof(IsMiniPlayerVisible));
        OnPropertyChanged(nameof(ShowMiniPlayerBar));
        OnPropertyChanged(nameof(PlayingWork));
        NotifyActionWork();
        RefreshTranscript();
        UpdateViewerItems();
        UpdateTabTitle(); // 2026-11-13: 動画を開いたタブも、ビューアと同じく見ている作品の名前にする
    }

    /// <summary>音声の画面で開く作品か。</summary>
    private bool IsInAppAudio(WorkRow row) => HasContents(row.Work) && CanPlay(row.Work) && !IsLoose(row.Work) && RootPathOf(row) is not null;

    /// <summary>アプリ内のプレイヤーで再生する動画か。</summary>
    private bool IsInAppVideo(WorkRow row) => row.Work.Kind == MediaKind.Video && CanPlay(row.Work) && RootPathOf(row) is not null;

    /// <summary>
    /// 動画の作品を開く。ファンサイトの投稿で画像・ZIP もあるもの（動画の多い投稿）は、ビューアで画像と動画を同じ並びで見る
    /// （2026-11-13 ユーザー希望「画像と動画を同じ欄で並べてほしい」）。ほかはプレイヤーで再生する。
    /// </summary>
    private async Task OpenVideoAsync(WorkRow row)
    {
        var open = _viewerOpen;
        if (!await IsBackAsync(row))
            return;
        var hasPictures = await IsVideoPostWithPicturesAsync(row);
        if (open != _viewerOpen)
            return; // 確かめている間に、あとから別の作品を選んだ
        if (hasPictures)
            await OpenViewerAsync(row);
        else
            await OpenPlayerAsync(row);
    }

    /// <summary>動画の多いファンサイトの投稿で、画像・ZIP もあるもの（ビューアで開く）。</summary>
    private async Task<bool> IsVideoPostWithPicturesAsync(WorkRow row) =>
        row.Work.Kind == MediaKind.Video && LibraryService.IsPost(row.Work) && await Task.Run(() => _library.PostHasPictures(row.Work));

    /// <summary>開く操作の番号（あとから始めた読み込みが先に済んだら、古い結果は捨てる）。</summary>
    private int _playerOpen;

    /// <summary>いちばん新しく動画を開いた操作の番号（<see cref="_playerOpen"/> と同じ間は、その動画を開いている途中か、開いている）。</summary>
    private int _videoOpen;

    /// <summary>左の一覧で動画のほかを選んだ: 開く途中の動画を、あとから出さない（流している音と、流し始めている音は止めない）。</summary>
    private void ForgetOpeningVideo()
    {
        if (!IsVideoOpen && _videoOpen != _playerOpen)
            return;
        ++_playerOpen;
        _playerOpening = null;
        if (YieldSaves && !IsVideoOpen)
            SaveGate.Release();
    }

    /// <summary>アプリ内で再生できる作品か（再生部品があるときだけ）。</summary>
    public bool CanPlay(WorkSummary work) => _players is not null && IsPlayable(work);

    public static bool IsPlayable(WorkSummary work) => work.Kind switch
    {
        MediaKind.Video => work.Unit != WorkUnit.File || FileClassifier.Classify(work.SourcePath) == FileCategory.Video,
        // 音声の ZIP は展開せずに中の曲を再生する。RAR・7z の中の音声は再生しない（既定のアプリで開く。2026-11-28。ADR 0009）
        MediaKind.Audio => work.Unit != WorkUnit.File || FileClassifier.Classify(work.SourcePath) == FileCategory.Audio
            || (FileClassifier.Classify(work.SourcePath) == FileCategory.Archive && ArchiveFormats.IsZip(work.SourcePath)),
        _ => false,
    };

    /// <summary>
    /// 作品の既定の曲の一覧を再生する。fromStart でなければ続きから。再生中の同じ動画なら読み直さずに続ける。
    /// </summary>
    private async Task OpenPlayerAsync(WorkRow row, bool fromStart = false)
    {
        var work = row.Work;
        var at = _openAtMs;
        _openAtMs = null;
        if (!fromStart && work.Kind == MediaKind.Video && Player is { IsVideo: true } open && _playerWork?.Work.Id == work.Id)
        {
            if (_playerTab is { } playing)
                ActivateTab(playing); // ほかのタブで流している動画は、そのタブへ移る
            LeaveContents();
            if (at is { } place)
                open.Seek(place / 1000.0);
            open.Resume();
            return;
        }
        if (!await IsBackAsync(row))
            return;
        var isNext = ReferenceEquals(_openingNext, row); // 消した・移したあとの次の作品: 結果の知らせを上書きしない
        if (AlbumOf(work) is { } album)
        {
            await PlayAlbumAsync(album, work, fromStart, at);
            return;
        }
        if (work.Kind == MediaKind.Video)
        {
            HoldSaves(OpeningLimit);
            StopCardFrames(); // 押したカードのコマを取り出している途中なら、同じ HDD を取り合わないようにやめる
        }
        _playerOpening = Stopwatch.GetTimestamp();
        var request = ++_playerOpen;
        if (work.Kind == MediaKind.Video)
            _videoOpen = request;
        await _variantSave;
        var roots = _roots;
        var tab = _activeTab;
        // 続きの位置（C: の DB）と、ファイルの確かめ（HDD）は、別々に進める
        var reading = OnOwnThread(() => _library.GetProgress(work));
        var checking = OnOwnThread(() => _library.OpenPlaylist(work, roots));
        var progress = await reading;
        var single = SingleVideoPath(work, roots);
        var isLate = single is not null && await Task.WhenAny(Task.Delay(CheckPatience), checking) != checking;
        var (items, error) = isLate ? ([new PlaylistItem(single!, Path.GetFileName(work.SourcePath))], null) : await checking;
        if (request != _playerOpen)
            return; // あとから別の作品を開いた
        if (work.Kind == MediaKind.Video && !ReferenceEquals(tab, _activeTab))
        {
            _playerOpening = null; // 読み込む間に、ほかのタブへ移った（ビューアと同じく開かない）
            return;
        }
        if (items is null)
        {
            _playerOpening = null;
            StatusText = $"「{row.Title}」を再生できません: {error}";
            return;
        }

        var index = fromStart ? 0 : Math.Clamp(progress?.Page ?? 0, 0, items.Count - 1);
        var start = fromStart ? 0 : (at ?? progress?.PositionMs ?? 0) / 1000.0;
        if (!StartPlayer(row, items, index, start, i => i, isResume: at is null))
            return;
        if (!isNext)
            Note(start > 0 || index > 0
                ? $"「{row.Title}」を{(items.Count > 1 ? $" {index + 1} 曲目の" : "")} {PlayerViewModel.Clock(start)} から再生します{(at is null ? "（続きから）" : "")}"
                : $"「{row.Title}」を再生します");
        if (isLate)
            await CloseIfMissingAsync(row, checking, Player!);
    }

    /// <summary>ファイルがあるかの確かめを、これより長くは待たずに開き始める（混んでいる HDD では、確かめるだけで 1 秒以上かかる。開くときにどうせ同じ所を読む）。</summary>
    public TimeSpan CheckPatience { get; init; } = TimeSpan.FromMilliseconds(60);

    /// <summary>ファイル 1 つの動画の場所（ほかの作品なら null。中のファイルを並べてからでないと開けない）。</summary>
    private string? SingleVideoPath(WorkSummary work, IReadOnlyList<RootStatus> roots) =>
        work is not { Kind: MediaKind.Video, Unit: WorkUnit.File } ? null : IsLoose(work) ? work.SourcePath : _library.FullPathOf(work, roots);

    /// <summary>確かめ終える前に開いた動画のファイルが、やはりなかった: 閉じて理由を出す。</summary>
    private async Task CloseIfMissingAsync(WorkRow row, Task<(IReadOnlyList<PlaylistItem>? Items, string? Error)> checking, PlayerViewModel player)
    {
        if (await checking is not { Items: null, Error: var error } || !ReferenceEquals(Player, player))
            return;
        ClosePlayer();
        StatusText = $"「{row.Title}」を再生できません: {error}";
    }

    /// <summary>
    /// 専用のスレッドで動かす。Task.Run の順番待ち（サムネイルなどが HDD を待って、使えるスレッドを使い切っていると数秒かかる）に並ばない。
    /// </summary>
    private static Task<T> OnOwnThread<T>(Func<T> work) =>
        Task.Factory.StartNew(work, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);

    /// <summary>動画を開いている間、保存の書き込みを待たせる長さの上限。</summary>
    private static readonly TimeSpan OpeningLimit = TimeSpan.FromSeconds(12);

    /// <summary>動画を開いている間、保存の書き込みを待たせるか（アプリ全体に効くので、テスト・見本の画面ではしない）。</summary>
    public bool YieldSaves { get; init; }

    private void HoldSaves(TimeSpan atMost)
    {
        if (YieldSaves)
            SaveGate.Hold(atMost);
    }

    /// <summary>動画を開く操作をした時刻（測るため）。</summary>
    private long? _playerOpening;

    /// <summary>
    /// 開いた動画が流れ始めるまで（途中で読み込みを待って止まったときも）保存の書き込みを待たせ、流れ始めたら次の動画の用意をする。
    /// 1.5 秒以上かかったら、どこで待ったかを crash.log に残す（作品の名前は書かない）。
    /// </summary>
    private void WatchOpening(PlayerViewModel player, long began, long creating, long created)
    {
        var isFirst = true;
        player.PropertyChanged += (_, e) =>
        {
            if (!ReferenceEquals(Player, player))
                return;
            if (e.PropertyName == nameof(PlayerViewModel.IsLoading))
                HoldSaves(player.IsLoading ? OpeningLimit : TimeSpan.FromSeconds(1.5)); // 次の動画へ進んだ・開き終えて、先を少し読むまで
            else if (e.PropertyName == nameof(PlayerViewModel.IsBuffering))
                HoldSaves(player.IsBuffering ? OpeningLimit : TimeSpan.FromSeconds(4)); // 足りなくなった先を、取り戻すまで
        };
        player.Opened += times =>
        {
            if (!ReferenceEquals(Player, player))
                return;
            var before = isFirst ? Stopwatch.GetElapsedTime(began, created).TotalSeconds : 0;
            if (before + times.Total >= 1.5)
                MediaShelf.App.Collect.CrashLog.Write($"動画の始まり {before + times.Total:0.0} 秒（"
                    + (isFirst ? $"一覧と続きから {Stopwatch.GetElapsedTime(began, creating).TotalSeconds:0.0}・再生部品 {Stopwatch.GetElapsedTime(creating, created).TotalSeconds:0.0}・" : "")
                    + $"ファイル {times.File:0.0}・最初のコマ {times.Total - times.File:0.0}）{(times.Slow is null ? "" : $"・待った所: {times.Slow}")}");
            isFirst = false;
            _ = WarmNextAsync(player);
        };
    }

    /// <summary>次に開く動画の頭を、先に読んでおく関数（アプリでだけ入れる。<see cref="VideoHead.Warm"/>）。</summary>
    public Action<string>? WarmVideo { get; init; }

    /// <summary>今の動画の先が、これだけ（秒）読めてから、次の動画の用意をする。</summary>
    private const double SpareForNext = 15;

    /// <summary>
    /// 一覧の次の動画の、始まりと索引だけを先に読んでおく（数 MB。Windows のメモリに残るので、次へ進んだときにディスクを待たない）。
    /// 新着の整理で 1 本ずつ見ていくときに効く。今の動画の先読みが足りている間だけ読む。
    /// </summary>
    private async Task WarmNextAsync(PlayerViewModel player)
    {
        if (WarmVideo is not { } warm || NeighborOf(+1)?.Work is not { } next || SingleVideoPath(next, _roots) is not { } path)
            return;
        while (ReferenceEquals(Player, player) && !await Task.Run(() => player.HasReadAhead(SpareForNext)))
            await Task.Delay(500);
        if (ReferenceEquals(Player, player))
            await OnOwnThread(() =>
            {
                warm(path);
                return true;
            });
    }

    /// <summary>
    /// 動画の作品を選んだ: まもなく開くとみて、映像を出す用意（ウィンドウと GPU）を裏で始める。開くまでの間に済むので、初めの 1 本も早く映る。
    /// </summary>
    private void PrepareVideo(WorkRow? row)
    {
        if (!YieldSaves || Player is not null || VideoWindow == 0 || _players is not { } players || row is not { Work.Kind: MediaKind.Video })
            return;
        var options = VideoOptions();
        Task.Run(() =>
        {
            try
            {
                players.Prepare(options);
            }
            catch (PlaybackException)
            {
                // 使えないときは、開いたときに理由を出す
            }
        });
    }

    private PlayerOptions VideoOptions() =>
        new(VideoWindow, Volume: _playerVolume.For(isVideo: true), ReadAheadMb: PlayerOptions.LongReadAhead, Reuse: true);

    /// <summary>映像のウィンドウを壊す前に、残してある再生部品を手放す。</summary>
    internal void ForgetVideoWindow(nint window) => _players?.Forget(window);

    /// <summary>
    /// プレイヤーを作って再生を始める。resumeIndex は、この曲の一覧の何番目かを続きからの何曲目（作品の既定の一覧での番号）に直す
    /// （中身の画面でフォルダーの曲だけを流すとき。既定の一覧にない曲なら null で、位置は保存しない）。
    /// workAt は、曲の場所からその曲の作品を引く（1 曲ずつの作品が並ぶフォルダー。位置と聴いた記録は、その曲に残す）。
    /// </summary>
    private bool StartPlayer(WorkRow row, IReadOnlyList<PlaylistItem> items, int index, double start, Func<int, int?> resumeIndex, bool paused = false, Func<string, WorkSummary?>? workAt = null, bool isResume = false)
    {
        var work = row.Work;
        // 音声の作品に入っている動画も、映像を出して流す（2027-01-02 ユーザー指摘。前は音だけで開いていた）
        var isVideo = work.Kind == MediaKind.Video || FileClassifier.Classify(items[index].Path) == FileCategory.Video;
        BeginViewedSwap();
        try
        {
            StopPlayer(); // 二重再生しない
            if (isVideo)
                HoldSaves(OpeningLimit);
            var creating = Stopwatch.GetTimestamp();
            IMediaPlayer media;
            try
            {
                UiActivity.Mark("Player.Create"); // 2026-11-20 フリーズ対策の見張り（再生部品を画面のスレッドで作る。#7）
                media = _players!.Create(isVideo ? VideoOptions() : new PlayerOptions(VideoEnabled: false, Volume: _playerVolume.For(isVideo: false), ReadAheadMb: PlayerOptions.LongReadAhead));
            }
            catch (PlaybackException ex)
            {
                StatusText = $"「{row.Title}」を再生できません: {ex.Message}";
                return false;
            }
            if (isVideo)
            {
                // 左の一覧を絞っている（同じフォルダーの動画）とき、その中の動画へ移るなら絞ったまま（v1.14.1）
                var kept = KeptViewerList(row);
                DisposeViewer(); // 読み込めてから切り替える（ビューアから動画へ移るときに一覧が見えない）
                (_viewerList, _viewerListLabel) = kept;
            }
            StartPlayerCore(row, media, items, index, start, isVideo, resumeIndex, paused, workAt, isResume);
            MarkPlayingInContents();
            if (isVideo)
            {
                LeaveContents();
                WatchOpening(Player!, _playerOpening is { } began && began < creating ? began : creating, creating, Stopwatch.GetTimestamp());
            }
            _playerOpening = null;
        }
        finally
        {
            EndViewedSwap();
        }
        SaveResume(Player!, workAt?.Invoke(items[index].Path) ?? work, resumeIndex(index), start); // 最後に開いた日時も残す
        return true;
    }

    private void StartPlayerCore(WorkRow row, IMediaPlayer media, IReadOnlyList<PlaylistItem> items, int index, double start, bool isVideo, Func<int, int?> resumeIndex, bool paused, Func<string, WorkSummary?>? workAt, bool isResume)
    {
        var work = row.Work;
        WorkSummary At(int i) => workAt?.Invoke(items[i].Path) ?? work;
        var player = new PlayerViewModel(media, workAt is null ? row.DisplayName : AudioAlbum.Of(work)?.Title ?? row.DisplayName, items, isVideo, index, start, paused,
            transcriptSubtitle: IsFeatureOn(Feature.Transcripts) ? _library.TranscriptSubtitleFile : null,
            sides: _players is { } players ? new(players.FindOnlySide, () => _library.GetBothSides(work), on => _library.SetBothSides(work, on)) : null,
            startNear: isVideo && isResume) { Work = row, AutoNextWork = AutoNextWork };
        player.PlaylistFinished += () =>
        {
            if (AutoNextWork)
                _ = OpenNeighborAsync(+1, auto: true);
        };
        player.ProgressChanged += (i, seconds) => SaveResume(player, At(i), resumeIndex(i), seconds);
        player.WorkRequested += delta => _ = OpenNeighborAsync(delta);
        player.VolumeChanged += volume =>
        {
            _playerVolume = _playerVolume.With(isVideo, volume);
            SaveSettings();
        };
        player.CloseRequested += ClosePlayer;
        player.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName is nameof(PlayerViewModel.Duration) or nameof(PlayerViewModel.ItemTitle))
                RefreshPartInfo(); // v0.67.0: 情報の欄の長さ・再生中のファイル
            FollowTranscript(player, e.PropertyName);
            if (e.PropertyName == nameof(PlayerViewModel.Position) && Contents is { } contents && ReferenceEquals(contents.NowPlaying, player))
                contents.Follow(player.Position); // 台本・字幕の、今読んでいる行
            if (e.PropertyName is nameof(PlayerViewModel.IsPaused) or nameof(PlayerViewModel.IsFinished) or nameof(PlayerViewModel.Error))
                TellJobConditions();
            if (e.PropertyName == nameof(PlayerViewModel.Index))
            {
                MarkPlayingInContents();
                if (workAt is not null && ReferenceEquals(Player, player))
                {
                    EndPlaying();
                    FollowPlaying(player, At(player.Index)); // 聴いた記録も、曲ごと
                }
            }
            else if (e.PropertyName == nameof(PlayerViewModel.AutoNextWork) && player.AutoNextWork != AutoNextWork)
            {
                AutoNextWork = player.AutoNextWork; // 再生バーの「自動で次へ」
                StatusText = AutoNextWork ? "作品の最後まで再生したら、一覧で次の作品を続けて再生します" : "作品の最後で止めます（次の作品へは進みません）";
            }
        };
        _playerWork = row;
        _playerTab = _activeTab;
        _resumeIndex = resumeIndex;
        _workAt = At;
        Player = player;
        FollowPlaying(player, At(index));
    }

    private Func<int, int?> _resumeIndex = i => i;

    /// <summary>流している一覧の何番目かの、作品（フォルダーに並ぶ 1 曲ずつの作品なら、その曲）。</summary>
    private Func<int, WorkSummary>? _workAt;

    /// <summary>
    /// 続きからを保存する。既定の一覧にない曲（null）は位置を保存せず、最後に開いた日時だけを残す。
    /// isLeaving: 閉じるとき。止めたままの間にスマホで見進めていたら、そちらを残す（<see cref="SaveProgressOnLeaving"/> と同じ）。
    /// </summary>
    private void SaveResume(PlayerViewModel player, WorkSummary work, int? index, double seconds, bool isLeaving = false)
    {
        if (IsLoose(work) || isLeaving && player.IsFollowing)
            return; // ライブラリの外のファイル（v1.13.0）は残さない
        var (now, seen) = (DateTime.UtcNow, player.SyncedUtc);
        if (!isLeaving)
            player.SyncedUtc = now;
        if (index is { } i)
        {
            SavePlayback(work, i, seconds, now, isLeaving ? seen : null);
            return;
        }
        _progressSave = _progressSave.ContinueWith(_ =>
        {
            try
            {
                var saved = _library.GetProgress(work);
                _library.SaveProgress(work, saved?.Page ?? 0, saved?.PositionMs ?? 0, now, isLeaving ? seen : null);
            }
            catch (DbException)
            {
                // 保存できなくても再生は続ける
            }
        }, TaskScheduler.Default);
    }

    /// <summary>次の話・前の話: 一覧で前後にある同じ種類の作品を再生する。auto なら作品の最後まで再生して自動で進んだ。</summary>
    private async Task OpenNeighborAsync(int delta, bool auto = false)
    {
        if (_playerWork is not { } playing || IsVideoAway) // ほかのタブの一覧では、次が分からない
            return;
        if (NeighborOf(delta) is not { } row)
        {
            StatusText = delta > 0 ? "一覧の最後の作品です" : "一覧の最初の作品です";
            return;
        }
        var next = AlbumOf(row.Work);
        var isShown = IsPlayingShown;
        var fromVideo = IsVideoInAudio;
        if (auto)
            Note($"次の作品「{next?.Album.Title ?? row.Title}」へ進みます");
        if (next is not null)
            await PlayAlbumAsync(next, null, fromStart: false);
        else if (IsLoose(row.Work))
            await OpenLooseRowAsync(row);
        else
            await OpenPlayerAsync(row);
        if (isShown && IsContentsOpen || fromVideo && Player is { IsVideo: false } && _playerWork?.Work.Id != playing.Work.Id)
            await ExpandSheetAsync(); // 音声の画面も、次の作品へ
    }

    /// <summary>再生中の作品の、一覧で前後にある同じ種類の作品（なければ null）。</summary>
    private WorkRow? NeighborOf(int delta)
    {
        if (_playerWork is not { } current || IsVideoAway)
            return null;
        var kind = current.Work.Kind;
        // 左の一覧を絞っている（エクスプローラーから開いた動画の、同じフォルダーの動画）ときはその中で前後へ（v1.14.1）
        var works = (_viewerList ?? (kind == MediaKind.Audio && IsTreeView ? TracksInView : ViewedSource)).Where(r => r.Work.Kind == kind && CanPlay(r.Work) && !_leaving.Contains(r.Work.Id)).ToList();
        var playing = AlbumOf(current.Work); // 同じフォルダーの曲は、もう続けて流した
        bool IsPlaying(WorkRow r) => r.Work.Id == current.Work.Id || playing?.Contains(r.Work.Id) == true;
        var index = (delta > 0 ? works.FindLastIndex(IsPlaying) : works.FindIndex(IsPlaying)) + delta;
        return index < 0 || index >= works.Count ? null : works[index];
    }

    /// <summary>流したままの動画のタブへ戻る（画面の下の再生バー）。</summary>
    [RelayCommand]
    private void ReturnToVideo()
    {
        if (IsVideoAway && _playerTab is { } tab)
            ActivateTab(tab);
    }

    /// <summary>音声の作品に入っている動画を見ている。</summary>
    private bool IsVideoInAudio => IsVideoOpen && _playerWork is { Work.Kind: MediaKind.Audio };

    /// <summary>再生を止めて閉じる。音声の作品に入っている動画なら、その作品の音声の画面に戻る。</summary>
    [RelayCommand]
    private void ClosePlayer()
    {
        if (!IsVideoInAudio || _playerWork is not { } work)
        {
            ClosePlayerToList();
            return;
        }
        if (Contents?.Work.Work.Id != work.Work.Id)
        {
            StopPlayer();
            _ = ShowContentsAsync(work, work.Album is not null); // ほかのタブで、別の作品の中身を出していた
            return;
        }
        BeginViewedSwap(); // 途中で一覧の画面が見えないように
        IsSheetExpanded = true;
        StopPlayer();
        EndViewedSwap();
        UpdateTabTitle();
    }

    /// <summary>再生を止めて閉じ、一覧に戻る。位置を保存し、再生していた作品を一覧で選ぶ。</summary>
    private void ClosePlayerToList()
    {
        var last = IsVideoAway ? null : _playerWork;
        StopPlayer();
        if (last is not null && GalleryRowOf(last) is var shown && Works.Contains(shown))
            SelectedItem = shown; // フォルダー画面ではそのファイルの行
        // ビュワーだけのモードで再生していたら、ここからふつうの MediaShelf として動く（v1.13.0）
        _ = LeaveViewerOnlyAsync();
    }

    /// <summary>アプリの終了時: 再生を止めて位置を保存し、保存が終わるまで待つ。起動中のゲームは閉じた時点までの時間を足す。</summary>
    public void StopPlaybackForExit()
    {
        HideHoverPreview();
        StopPlayer();
        _players?.Forget();
        EndViewing();
        MediaShelf.App.Collect.CrashLog.Write("終了処理 再生を止めた");
        ForgetUndo(); // もう取り消せないので、ごみ箱へ移した作品の記録を DB から消す（2026-11-20）
        RecordRunningGamesForExit();
        _jobStore?.Wait(TimeSpan.FromSeconds(5));
        if (!_progressSave.Wait(TimeSpan.FromSeconds(5)))
            MediaShelf.App.Collect.CrashLog.Write("終了処理 続きからの位置の保存が 5 秒で終わらなかった");
    }

    private void StopPlayer()
    {
        if (Player is not { } player)
            return;
        if (_playerWork is { } row)
        {
            var (index, seconds) = player.ResumePoint;
            SaveResume(player, _workAt?.Invoke(index) ?? row.Work, _resumeIndex(index), seconds, isLeaving: true);
        }
        EndPlaying();
        player.Dispose();
        if (YieldSaves)
            SaveGate.Release();
        ++_playerOpen;
        if (player.IsVideo)
            _openingNext = null;
        if (IsVideoAway && _playerTab is { Place: { } place } tab)
            (tab.Title, tab.Glyph, tab.TileKey, tab.Path) = place;
        _playerWork = null;
        _playerTab = null;
        Player = null;
        if (Viewer is null && !IsContentsOpen && ViewerCurrent is not null)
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
        _workAt = null;
        MarkPlayingInContents();
    }

    /// <summary>続きからの位置（何曲目・何秒）を裏で保存する。</summary>
    private void SavePlayback(WorkSummary work, int index, double seconds, DateTime? at = null, DateTime? unlessAfter = null)
    {
        var milliseconds = (long)Math.Round(Math.Max(0, seconds) * 1000);
        _progressSave = _progressSave.ContinueWith(_ =>
        {
            try
            {
                _library.SaveProgress(work, index, milliseconds, at, unlessAfter);
            }
            catch (DbException)
            {
                // 保存できなくても再生は続ける（次の知らせで再び保存する）
            }
        }, TaskScheduler.Default);
    }
}
