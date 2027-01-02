using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using MediaShelf.App.Services;
using MediaShelf.Core.Catalog;
using MediaShelf.Core.Features;
using MediaShelf.Core.Model;

namespace MediaShelf.App.ViewModels;

// 作品の中身の画面（2026-10-29 ユーザー希望: DLsite のような構成のメニュー）。音声の作品の中のフォルダー・ファイルを木で見せ、
// 曲を選ぶとそのフォルダーの曲だけを流す。ZIP は展開しない。
// ほかのビューアと同じく、左のサイドバーに今のフォルダー・絞り込みの作品を並べ、その横に出す（2027-01-01 ユーザー希望）。
// 一覧に戻っている間は、再生バーの絵か作品名を押すと、再生中の作品の中身を出す。
public sealed partial class ShellViewModel
{
    [ObservableProperty]
    public partial WorkContentsViewModel? Contents { get; private set; }

    /// <summary>中身の画面を広げている（中身を読めていれば、画面に出ている）。</summary>
    [ObservableProperty]
    public partial bool IsSheetExpanded { get; private set; }

    public bool IsContentsOpen => Contents is not null && IsSheetExpanded;

    /// <summary>流している作品の中身を出している（再生の操作は、その画面の下の段でする）。</summary>
    public bool IsPlayingShown => IsContentsOpen && Contents!.NowPlaying is not null;

    /// <summary>音声の画面の、曲とファイルの一覧をしまう（終了しても覚える）。</summary>
    [ObservableProperty]
    public partial bool HidesAudioList { get; private set; }

    [RelayCommand]
    private void ToggleAudioList()
    {
        HidesAudioList = !HidesAudioList;
        SaveSettings();
    }

    partial void OnContentsChanged(WorkContentsViewModel? oldValue, WorkContentsViewModel? newValue)
    {
        oldValue?.IsShown = false;
        newValue?.IsShown = true;
        newValue?.IsSheetShown = IsSheetExpanded;
        oldValue?.Release();
        NotifyContentsShown();
    }

    partial void OnIsSheetExpandedChanged(bool value)
    {
        Contents?.IsSheetShown = value;
        NotifyContentsShown();
    }

    private void NotifyContentsShown()
    {
        OnPropertyChanged(nameof(IsContentsOpen));
        OnPropertyChanged(nameof(ShowVideoPlayer));
        OnPropertyChanged(nameof(ShowMiniPlayerBar));
        OnPropertyChanged(nameof(IsMediaListVisible));
        OnPropertyChanged(nameof(IsNavVisible));
        OnPropertyChanged(nameof(ViewerVolumes));
        OnPropertyChanged(nameof(ViewerVolumesOwner));
        NotifyVolumePicks();
        if (_viewedSwaps == 0 && ViewedRow() is null)
            SetViewerCurrent(null);
        NotifyActionWork();
        UpdateViewerItems();
        UpdateTabTitle();
    }

    public static bool HasContents(WorkSummary work) => work.Kind == MediaKind.Audio && IsPlayable(work);

    /// <summary>再生バーの絵か作品名を押した: 再生中の作品の中身を出していればしまい、しまっていれば（ほかの作品の中身なら入れ替えて）広げる。動画なら、そのタブへ戻る。</summary>
    [RelayCommand]
    private async Task ToggleContentsAsync()
    {
        if (Player is { IsVideo: true })
            ReturnToVideoCommand.Execute(null);
        else if (IsSheetExpanded && Contents?.Work.Work.Id == _playerWork?.Work.Id)
            CloseContents();
        else
            await ExpandSheetAsync();
    }

    /// <summary>再生中の作品の中身を出す（読み込み済みならそのまま）。</summary>
    [RelayCommand]
    private async Task ExpandSheetAsync()
    {
        if (_playerWork is not { } row)
            return;
        if (Contents?.Work.Work.Id == row.Work.Id || await LoadContentsAsync(row))
            IsSheetExpanded = true;
    }

    /// <summary>作品の中身（音声のメニュー）を広げる。開いた直後の音声と、右クリックの「中身を表示」。まだ再生しない。</summary>
    [RelayCommand]
    private Task ShowContentsAsync(WorkRow? row) => ShowContentsAsync(row, wholeAlbum: false);

    /// <param name="wholeAlbum">1 曲ずつの作品が並ぶフォルダーのカードを開いた（曲を開いたときは、その曲を選んでおく）。</param>
    /// <param name="replaces">見ているビューア・動画と入れ替える（左の一覧で選んだ・次の作品へ進んだ）。でなければ、後ろに残す。</param>
    private async Task ShowContentsAsync(WorkRow? row, bool wholeAlbum, bool replaces = false)
    {
        if (row is null && SelectedItem is WorkRow selected)
            row = selected;
        if (row is null || !HasContents(row.Work))
            return;
        using var loading = BeginLoading($"「{row.Title}」の中身を読み込んでいます…");
        var request = ++_contentsOpen;
        if (replaces)
        {
            ++_viewerOpen; // 読み込み中のビューア・動画は開かない
            _viewerLoadingId = null;
            ForgetOpeningVideo();
        }
        var viewer = _viewerOpen;
        var contents = await BuildContentsAsync(row, wholeAlbum: wholeAlbum);
        if (request != _contentsOpen || replaces && viewer != _viewerOpen)
            return; // あとから別の作品を開いた
        if (contents is null)
        {
            UpdateViewerItems(); // 左の一覧の選択を、見ている作品へ戻す
            return;
        }
        BeginViewedSwap();
        var kept = KeptViewerList(row);
        if (replaces)
        {
            if (IsVideoOpen)
                StopPlayer();
            DisposeViewer();
        }
        if (Viewer is null && !IsVideoOpen)
            (_viewerList, _viewerListLabel) = kept;
        UseContents(contents);
        IsSheetExpanded = true;
        EndViewedSwap();
        UpdateTabTitle();
    }

    /// <summary>中身を出す操作の番号（あとから始めた読み込みが先に済んだら、古い結果は捨てる）。</summary>
    private int _contentsOpen;

    /// <summary>前後の音声の作品の中身を出す（音声の画面の Ctrl+←→。流しているときは、流す作品も替える）。</summary>
    [RelayCommand]
    private async Task OpenContentsNeighborAsync(string? direction)
    {
        var delta = direction == "next" ? +1 : -1;
        if (IsPlayingShown)
        {
            await OpenNeighborAsync(delta);
            return;
        }
        var works = ViewerItems.Where(IsInAppAudio).ToList();
        var at = (delta > 0 ? works.FindLastIndex(IsViewing) : works.FindIndex(IsViewing)) + delta;
        if (at < 0 || at >= works.Count)
            StatusText = delta > 0 ? "一覧の最後の作品です" : "一覧の最初の作品です";
        else
            await ShowContentsAsync(works[at], works[at].Album is not null);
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
        if (IsBesideViewer && !IsContentsOpen)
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
        UseContents(contents);
        return true;
    }

    private void UseContents(WorkContentsViewModel contents)
    {
        contents.CloseRequested += CloseContents;
        Contents = contents;
        MarkPlayingInContents();
        _ = contents.LoadJacketAsync();
        _ = contents.LoadLengthsAsync();
    }

    private async Task<WorkContentsViewModel?> BuildContentsAsync(WorkRow row, bool quiet = false, bool wholeAlbum = true)
    {
        var album = AlbumOf(row.Work);
        var opened = album is null || wholeAlbum ? null : row.Work;
        if (album is not null)
            row = RowFor(album.Lead);
        var work = row.Work;
        var roots = _roots;
        if (album is not null)
            await _progressSave;
        var (entries, error, resume, preferred) = await Task.Run(() =>
        {
            if (album is not null)
            {
                var (all, problem) = _library.ListAlbum(album, roots);
                var version = _library.GetPreferredVariant(work);
                return (all, problem, all is null ? null : AlbumResumeText(album, opened, LibraryService.AlbumPlaylist(all, version, opened is null ? null : _library.FullPathOf(opened, roots)), roots), version);
            }
            var (list, reason) = _library.ListContents(work, roots);
            if (work.Unit == WorkUnit.File && list is [{ ZipEntry: null, Category: FileCategory.Audio } track])
                list = [track, .. LibraryService.FilesBeside(track.FullPath)]; // 1 曲だけの作品でも、隣の台本や画像を一緒に見られるように
            return (list, reason, list is null ? null : ResumeText(_library.GetProgress(work), _library.OpenPlaylist(work, roots).Items),
                list is null ? null : _library.GetPreferredVariant(work));
        });
        if (entries is null)
        {
            if (!quiet)
                StatusText = $"「{row.Title}」の中身を表示できません: {error}";
            return null;
        }
        return NewContents(row, [.. entries.Where(e => !IsAt(e.FullPath, _leavingFiles))], album, opened, resume, preferred);
    }

    private WorkContentsViewModel NewContents(WorkRow row, IReadOnlyList<ContentEntry> entries, AlbumTracks? album, WorkSummary? opened, string? resume, string? preferred)
    {
        var (work, roots) = (row.Work, _roots);
        var contents = new WorkContentsViewModel(row, entries)
        {
            OpenedTrackId = opened?.Id,
            CanChangeCover = _library.Covers is not null && !IsLoose(work),
            AlbumTitle = album?.Album.Title, ResumeText = resume, PreferredVariant = preferred, TextSize = _readingTextSize, AllowsTranscribe = IsFeatureOn(Feature.Transcripts),
            Transcript = path => ReadTranscript(path), ShowsCaptions = ShowsCaptions, ReadLengths = _library.ReadLengths,
        };
        contents.DefaultVariantRequested += variant =>
        {
            _variantSave = Task.Run(() => _library.SetPreferredVariant(work, variant));
            var said = $"「{contents.Title}」は「{variant}」を既定の版にしました（続きから再生・最初から再生で流します）";
            if (contents.IsTracksTab)
                Note(said); // 版のボタンを押しただけなので、見れば分かる
            else
                StatusText = said;
        };
        contents.PlayRequested += (items, index, seconds) => _ = PlayFromContentsAsync(row, items, index, seconds);
        contents.SeekRequested += seconds =>
        {
            Player?.Seek(seconds);
            Player?.Resume();
        };
        contents.Told += text => StatusText = text;
        contents.TextSizeChanged += size =>
        {
            _readingTextSize = size;
            SaveSettings();
        };
        contents.TranscribeRequested += (tracks, english) => _ = TranscribeContentsAsync(tracks, english);
        contents.FileActionRequested += (action, nodes) => _ = ContentFileActionAsync(contents, action, nodes);
        contents.CoverRequested += picture => _ = SetCoverAsync(contents, picture);
        contents.CoverFileRequested += () => _ = PickCoverAsync(contents);
        contents.PlayWorkRequested += fromStart => _ = AlbumOf(row.Work) is { } tracks ? PlayAlbumAsync(tracks, opened, fromStart) : OpenPlayerAsync(row, fromStart);
        if (opened is not null && _library.FullPathOf(opened, roots) is { } path)
            contents.PickTrack(path);
        return contents;
    }

    /// <summary>音声の画面の下に字幕を出す（操作の段の「字幕」。終了しても覚える）。</summary>
    [ObservableProperty]
    public partial bool ShowsCaptions { get; private set; }

    [RelayCommand]
    private void ToggleCaptions()
    {
        ShowsCaptions = !ShowsCaptions;
        Contents?.ShowsCaptions = ShowsCaptions;
        SaveSettings();
    }

    /// <summary>台本を読む字の大きさ。</summary>
    private double _readingTextSize = WorkContentsViewModel.DefaultTextSize;

    /// <summary>曲の文字起こし（読めなければ null）。</summary>
    private IReadOnlyList<TimedLine>? ReadTranscript(string path)
    {
        try
        {
            return _library.GetTranscript(path) is { } found ? [.. found.Lines.Select(l => new TimedLine(l.StartMs, l.EndMs, l.Text, l.Words))] : null;
        }
        catch (Exception ex) when (ex is System.Data.Common.DbException or System.IO.IOException)
        {
            return null;
        }
    }

    /// <summary>一覧に戻る（← ・Esc・マウスの戻る）。見ていた作品を一覧で選ぶ。再生中なら下に再生バーを出し、再生は続く。</summary>
    [RelayCommand]
    private void CloseContents()
    {
        var last = IsContentsOpen ? Contents!.Work : null;
        LeaveContents();
        if (last is null || IsMediaListVisible)
            return;
        if (GalleryRowOf(last) is var shown && Items.Contains(shown))
            SelectedItem = shown;
        else if (Items.OfType<GroupCard>().FirstOrDefault(c => c.IsAlbum && c.Rows.Any(r => r.Work.Id == last.Work.Id)) is { } card)
            SelectedItem = card;
        _ = LeaveViewerOnlyAsync();
    }

    /// <summary>音声の画面をしまう（一覧の選択は変えない）。</summary>
    private void LeaveContents()
    {
        IsSheetExpanded = false;
        // 別の作品を再生中なら、その作品以外の中身は残さない（次に広げたときは再生中の作品の中身を出す）
        if (Contents is { } contents && _playerWork is { } playing && contents.Work.Work.Id != playing.Work.Id)
            Contents = null;
        if (Viewer is null && !IsVideoOpen)
            _viewerList = null;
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
    private async Task PlayFromContentsAsync(WorkRow row, IReadOnlyList<PlaylistItem> items, int index, double seconds = 0, bool paused = false, bool quiet = false)
    {
        if (_players is null || items.Count == 0)
            return;
        if (AlbumOf(row.Work) is { } album)
        {
            if (StartPlayer(RowFor(album.Lead), items, index, seconds, _ => 0, paused, TrackFinder(album)) && !quiet)
                Note($"「{album.Album.Title}」の {items[index].Title} を再生します");
            return;
        }
        var roots = _roots;
        var isVideo = FileClassifier.Classify(items[index].Path) == FileCategory.Video;
        var (tab, request) = (_activeTab, 0);
        if (isVideo)
            _videoOpen = request = ++_playerOpen; // 開く前に左の一覧でほかを選んだら、あとから出さない（ForgetOpeningVideo）
        var (defaults, _) = await Task.Run(() => _library.OpenPlaylist(row.Work, roots));
        if (isVideo && (request != _playerOpen || !ReferenceEquals(tab, _activeTab)))
            return;
        var lookup = (defaults ?? []).Select((item, i) => (item.Path, i))
            .ToDictionary(x => x.Path, x => x.i, StringComparer.OrdinalIgnoreCase);
        if (StartPlayer(row, items, index, seconds, i => lookup.TryGetValue(items[i].Path, out var at) ? at : null, paused) && !quiet)
            Note($"「{row.Title}」の {items[index].Title} を再生します");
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
            contents.NowPlaying = same ? Player : null;
        }
        OnPropertyChanged(nameof(ShowMiniPlayerBar));
        RefreshPartInfo();
    }
}
