using System.IO;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using MediaShelf.App.Collect;
using MediaShelf.App.Services;
using MediaShelf.Collecting;
using MediaShelf.Core.Catalog;
using MediaShelf.Core.Model;
using Microsoft.Data.Sqlite;

namespace MediaShelf.App.ViewModels;

/// <summary>まとめて 1 作品にできるフォルダー（DLsite の作品と合ったもの）。</summary>
public sealed partial class AlbumChoice(string rootId, string folder, int tracks, DlsiteInfo info) : ObservableObject
{
    public string RootId { get; } = rootId;
    public string Folder { get; } = folder;
    public DlsiteInfo Info { get; } = info;
    public string Title => Info.Work!.Title;
    public string Note => string.Join("・", new[] { Info.Work!.MakerName, $"{tracks:N0} 曲", $"フォルダー「{Path.GetFileName(Folder)}」" }.Where(n => n is { Length: > 0 }));

    [ObservableProperty]
    public partial bool IsPicked { get; set; } = true;
}

/// <summary>
/// 音声作品の情報の自動設定（2026-12-23 ユーザー「音声作品のタイトルやIDからDlsiteのデータを読み込んで…登録してほしい」。調べるのは <see cref="DlsiteInfoWatcher"/>）。
/// 番号か題名が完全に同じ作品だけに入れ、迷うものはホームのカードか右クリックで選んでもらう。
/// </summary>
public sealed partial class ShellViewModel
{
    public const string DlsiteCandidatesLabel = "作品の候補";
    public const string AlbumsLabel = "まとめられる音声作品";

    private const string NoneOfTheseText = "どれでもない（調べた情報を入れない）";
    private const string TypeNumberText = "作品番号か URL を入れる…";

    private DlsiteInfoWatcher? _dlsiteInfo;
    private Task? _dlsiteLoop;
    private CancellationTokenSource? _dlsiteStop;
    private TaskCompletionSource _dlsiteWake = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private IReadOnlyList<DlsiteSubject> _dlsiteSubjects = [];
    private bool _lookUpDlsiteInfo = true;

    /// <summary>選んでもらうのを待っている音声作品の数（ホームのカード）。</summary>
    public int UndecidedDlsite { get; private set; }

    /// <summary>まとめて 1 作品にできるフォルダーの数（ホームのカード）。</summary>
    public int GroupableAlbums { get; private set; }

    /// <summary>音声作品の情報を DLsite で調べて入れる（設定）。外すと、調べるのをやめる（入れた情報は残る）。</summary>
    public bool LookUpDlsiteInfo
    {
        get => _lookUpDlsiteInfo;
        set
        {
            if (!SetProperty(ref _lookUpDlsiteInfo, value)) return;
            SaveSettings();
            RestartDlsiteLookup();
        }
    }

    /// <summary>成人向けの売り場も探してよいか（「R-18 の店・品も見る」と同じ設定。集めるの DLsite の検索も使う）。</summary>
    internal bool SearchesAdultFloor => ShopNewsAdult && ShowR18;

    private void RestartDlsiteLookup()
    {
        _dlsiteStop?.Cancel();
        StartDlsiteLookup();
    }

    /// <summary>前に調べた情報を使えるようにして（走査のたびに重ねる）、調べ始める。ライブラリを読み終えたあと、走査の前に呼ぶ。</summary>
    internal void StartDlsiteLookup(TimeSpan? firstDelay = null, DlsiteInfoWatcher? watcher = null, BookInfoWatcher? books = null)
    {
        if (IsDetachedWindow || string.IsNullOrEmpty(_dataDirectory) || ShopWatcher is not { } shops)
            return;
        _dlsiteInfo = watcher ?? _dlsiteInfo ?? new DlsiteInfoWatcher(_dataDirectory, shops);
        _bookInfo = books ?? _bookInfo ?? new BookInfoWatcher(_dataDirectory, _dlsiteInfo, shops, new HitomiReader());
        _bookInfo.Creators = _hitomiCreators;
        var (audio, book) = (_dlsiteInfo, _bookInfo);
        var video = VideoInfos!;
        _library.SiteNames = (path, unit, kind) => kind switch { MediaKind.Audio => audio.NamingOf(path, unit), MediaKind.Video => VideoNamingOf(video, path, unit), _ => book.NamingOf(path, unit) };
        _library.SiteRenamed = (from, to, unit, kind) =>
        {
            if (kind == MediaKind.Audio) audio.Carry(from, to, unit);
            else if (kind != MediaKind.Video) book.Carry(from, to, unit); // 動画は、名前の品番で覚えている
        };
        _ = ApplyVideoInfoAsync();
        if (!LookUpDlsiteInfo && !LookUpBookInfo || _dlsiteLoop is { IsCompleted: false } && _dlsiteStop is { IsCancellationRequested: false })
            return;
        _dlsiteStop = new CancellationTokenSource();
        _dlsiteLoop = WatchDlsiteAsync(firstDelay ?? TimeSpan.FromSeconds(40), _dlsiteStop.Token);
    }

    /// <summary>音声作品が増えたかもしれない: 休んでいれば、次の回をすぐ始める。</summary>
    private void WakeDlsiteLookup() => _dlsiteWake.TrySetResult();

    /// <summary>1 回りを終えるまで（テスト用）。</summary>
    internal Task DlsiteRound { get; private set; } = Task.CompletedTask;

    private async Task WatchDlsiteAsync(TimeSpan firstDelay, CancellationToken ct)
    {
        try
        {
            await Task.Delay(firstDelay, ct);
            while (true)
            {
                TimeSpan pause;
                try
                {
                    var round = LookUpAllAsync(ct);
                    DlsiteRound = round;
                    pause = await round ? TimeSpan.FromHours(6) : TimeSpan.FromMinutes(30);
                }
                catch (Exception ex) when (!ct.IsCancellationRequested)
                {
                    CrashLog.Write($"音声作品と本の情報を調べられなかった: {ex.Message}"); // 1 回の失敗で、次に起動するまで止めない
                    pause = TimeSpan.FromMinutes(30);
                }
                await Task.WhenAny(Task.Delay(pause, ct), _dlsiteWake.Task);
                ct.ThrowIfCancellationRequested();
            }
        }
        catch (OperationCanceledException)
        {
            // 設定で止めた・アプリを閉じる
        }
    }

    /// <summary>1 回り：音声作品のあとに本（スイッチの入っているものだけ）。</summary>
    internal async Task<bool> LookUpAllAsync(CancellationToken ct)
    {
        _dlsiteWake = new(TaskCreationOptions.RunContinuationsAsynchronously);
        return (!LookUpDlsiteInfo || _dlsiteInfo is not { } info || await LookUpDlsiteAsync(info, ct)) && (!LookUpBookInfo || _bookInfo is not { } books || await LookUpBooksAsync(books, ct));
    }

    /// <summary>まだの音声作品を順に調べて、入れる。最後まで調べたら true（つながらない・混んでいるときは false）。</summary>
    internal async Task<bool> LookUpDlsiteAsync(DlsiteInfoWatcher info, CancellationToken ct)
    {
        await ReadDlsiteSubjectsAsync(ct);
        await ApplyDlsiteAsync(info, ct); // 前に調べた分（表紙を取りそこねたもの・走査で増えた作品）
        var last = DateTime.UtcNow;
        var isWaiting = false;
        using var shown = new LookupActivity(this, "音声作品の情報を DLsite で調べています");
        while (await Task.Run(() => info.Due(_dlsiteSubjects, SearchesAdultFloor), ct) is [var next, ..] due)
        {
            shown.Left(due.Count);
            if (await info.LookUpAsync(next, SearchesAdultFloor, ct) is not { } found)
            {
                if (isWaiting)
                    await ApplyDlsiteAsync(info, ct);
                return false;
            }
            isWaiting |= found.IsUsed;
            ShowDlsiteCards();
            // 見つけた分をためて、まとめて入れる（1 作品ごとに一覧を作り直さない）
            if (isWaiting && DateTime.UtcNow - last >= SeriesBatch)
            {
                await ApplyDlsiteAsync(info, ct);
                (isWaiting, last) = (false, DateTime.UtcNow);
            }
        }
        if (isWaiting)
            await ApplyDlsiteAsync(info, ct);
        return true;
    }

    private async Task ReadDlsiteSubjectsAsync(CancellationToken ct)
    {
        var (works, roots) = (_allWorks, _roots);
        _dlsiteSubjects = await Task.Run(() => DlsiteInfoWatcher.SubjectsOf(works, ReadDlsiteFiles(), w => _library.FullPathOf(w, roots)), ct);
        ShowDlsiteCards();
    }

    /// <summary>「集める」で保存した音声作品の場所と番号（引き継いでいなければ空）。</summary>
    private IReadOnlyList<(string Path, string Id)> ReadDlsiteFiles()
    {
        try
        {
            return _dataDirectory is null || !CollectTakeover.IsOwned(_dataDirectory) ? [] : new Store(Path.Combine(_dataDirectory, CollectImport.FileName)).GetDlsiteFiles();
        }
        catch (Exception ex) when (ex is SqliteException or IOException)
        {
            return []; // 番号がなければ、題名で探す
        }
    }

    /// <summary>見つけてある情報を音声作品に入れて、変わった行だけを読み直す。サークルは作者別に足す。</summary>
    private async Task ApplyDlsiteAsync(DlsiteInfoWatcher info, CancellationToken ct = default)
    {
        var works = _allWorks.Where(w => w.Kind == MediaKind.Audio).ToList();
        await SaveCoversAsync(works, info.CoverKeyOf, info.SaveCoverAsync, ct);
        if (await ApplySiteInfoAsync(works, ct) is > 0 and var count)
            StatusText = $"音声作品 {count:N0} 件に、DLsite の情報を入れました";
        await AddDlsiteCirclesAsync(info);
    }

    /// <summary>中にも曲にも絵のない作品の表紙を取っておく。</summary>
    private async Task SaveCoversAsync(IReadOnlyList<WorkSummary> works, Func<string, WorkUnit, string?> keyOf, Func<string, CancellationToken, Task<bool>> save, CancellationToken ct)
    {
        var roots = _roots;
        var missing = await Task.Run(() => works.Where(w => w is { Availability: Availability.Online } && w.ThumbnailMode is ThumbnailMode.None or ThumbnailMode.Shell)
            .Select(w => (Work: w, Key: keyOf(w.SourcePath, w.Unit))).Where(w => w.Key is not null && !HasOwnPicture(w.Work, roots)).Select(w => w.Key!).Distinct().ToList(), ct);
        foreach (var key in missing)
        {
            if (await save(key, ct))
                await Task.Delay(TimeSpan.FromSeconds(1), ct);
        }
    }

    private bool HasOwnPicture(WorkSummary work, IReadOnlyList<RootStatus> roots) =>
        roots.FirstOrDefault(r => r.Root.Id == work.RootId)?.CurrentPath is not { } root || _thumbnails?.Load(work, root) is not null;

    private async Task AddDlsiteCirclesAsync(DlsiteInfoWatcher info)
    {
        var found = _dlsiteSubjects.Select(s => info.Get(s.Key)).OfType<DlsiteInfo>().Where(i => i is { IsUsed: true, CircleAdded: false }).DistinctBy(i => i.Key).ToList();
        if (found.Count == 0 || _dataDirectory is null || !CollectTakeover.IsOwned(_dataDirectory))
            return;
        var added = await Task.Run(() =>
        {
            try
            {
                var count = new Store(Path.Combine(_dataDirectory, CollectImport.FileName)).AddDlsiteCircles(found.Select(i => i.Work!));
                foreach (var i in found)
                    info.Put(info.Get(i.Key)! with { CircleAdded = true });
                return count;
            }
            catch (SqliteException)
            {
                return 0; // DB が使用中。次の回に足す
            }
        });
        if (added > 0)
            Creators?.AccountsChanged();
    }

    // ---- ホームのカード ----

    private IReadOnlyList<DlsiteInfo> WaitingDlsite() => _dlsiteInfo is not { } info ? []
        : [.. _dlsiteSubjects.Where(s => s.Kind != DlsiteSubjectKind.Track).Select(s => info.Get(s.Key)).OfType<DlsiteInfo>().Where(i => i.State == DlsiteInfoState.Undecided && i.Choices.Count > 0)
            .DistinctBy(i => i.Key).OrderBy(i => i.Name, StringComparer.CurrentCultureIgnoreCase)];

    private IReadOnlyList<AlbumChoice> Albums() => _dlsiteInfo is not { } info ? []
        : [.. _dlsiteSubjects.Where(s => s.Kind == DlsiteSubjectKind.Folder).Select(s => (Subject: s, Info: info.Get(s.Key))).Where(s => s.Info is { IsUsed: true, KeepTracks: false })
            .Select(s => new AlbumChoice(s.Subject.Works[0].RootId, s.Subject.Folder!, s.Subject.Works.Count, s.Info!)).OrderBy(a => a.Title, StringComparer.CurrentCultureIgnoreCase)];

    private void ShowDlsiteCards()
    {
        ShowBookProgress();
        ShowDlsiteCards(WaitingDlsite().Count, Albums().Count, WaitingBooks().Count);
    }

    internal void ShowDlsiteCards(int undecided, int albums, int books = 0)
    {
        if ((undecided, albums, books) == (UndecidedDlsite, GroupableAlbums, UndecidedBooks))
            return;
        (UndecidedDlsite, GroupableAlbums, UndecidedBooks) = (undecided, albums, books);
        OnPropertyChanged(nameof(UndecidedDlsite));
        OnPropertyChanged(nameof(GroupableAlbums));
        if (IsHomePage) Home.Show();
    }

    // ---- 選ぶ ----

    /// <summary>ホームの「作品の候補」: 作品を 1 つ選び、候補からどの作品かを決める。終わるまでくり返す。</summary>
    internal async Task ChooseDlsiteWorksAsync()
    {
        static string Line(string name, IReadOnlyList<DlsiteCandidate> choices) => $"{name}　→　{Describe(choices[0])}{(choices.Count > 1 ? $" ほか {choices.Count - 1}" : "")}";
        while (_dlsiteInfo is { } info)
        {
            List<(string Line, Func<Task<bool>> Choose)> waiting =
            [
                .. WaitingDlsite().Select(i => (Line(i.Name, i.Choices), (Func<Task<bool>>)(() => ChooseDlsiteWorkAsync(info, i)))),
                .. WaitingBooks().Select(i => (Line(i.Name, i.Choices), (Func<Task<bool>>)(() => ChooseBookAsync(_bookInfo!, i)))),
            ];
            if (waiting.Count == 0)
                return;
            var lines = waiting.Select(w => w.Line).ToList();
            var picked = _dialogs.Choose(DlsiteCandidatesLabel, "完全に同じ題名が見つからなかった作品です。1 つ選ぶと、どの作品かを決められます。", lines, lines[0], "選ぶ");
            if (picked is null || lines.IndexOf(picked) is not (>= 0 and var at) || !await waiting[at].Choose())
                return;
        }
    }

    private static string Describe(DlsiteCandidate c) => c.Maker is { Length: > 0 } maker ? $"{c.Title}（{maker}）" : c.Title;

    /// <summary>DLsite のどの作品かを決めて、入れる。やめたら false。</summary>
    private async Task<bool> ChooseDlsiteWorkAsync(DlsiteInfoWatcher info, DlsiteInfo one)
    {
        var choices = one.Choices.ToList();
        if (one.Work is { } now)
            choices = [new(now.Id, now.Title, now.MakerName), .. choices.Where(c => c.Id != now.Id)];
        List<string> lines = [.. choices.Select(c => $"{Describe(c)} — {c.Id}"), TypeNumberText, NoneOfTheseText];
        var selected = one.State == DlsiteInfoState.Declined || choices.Count == 0 && one.State != DlsiteInfoState.NotFound ? NoneOfTheseText : lines[0];
        var picked = _dialogs.Choose($"「{one.Name}」の情報", "選んだ作品のサークル・声優・ジャンル・題名などを入れます。ファイルの名前は変えません。", lines, selected, "決める");
        if (picked is null)
            return false;
        string? id = null;
        if (picked == TypeNumberText)
        {
            if (_dialogs.PromptText("DLsite の作品", "作品番号（RJ01234567 など）か、作品のページの URL を入れてください。", "", "調べる", [], t => DlsiteIdOf(t) is null ? "作品番号か、DLsite の作品のページの URL を入れてください" : null) is not { } text)
                return false;
            id = DlsiteIdOf(text);
        }
        else if (picked != NoneOfTheseText)
            id = choices[lines.IndexOf(picked)].Id;

        DlsiteWork? work = null;
        if (id is not null)
        {
            StatusText = $"DLsite の {id} を読んでいます…";
            var (isRead, read) = await info.ReadWorkAsync(id, CancellationToken.None);
            StatusText = "";
            if (read is null)
            {
                StatusText = !isRead ? DlsiteBusyText(info.IsResting) : $"DLsite に {id} は見つかりませんでした";
                return false;
            }
            work = read;
        }
        info.Decide(one, work);
        ShowDlsiteCards();
        await ApplyDlsiteAsync(info);
        return true;
    }

    private static string? DlsiteIdOf(string text) =>
        Uri.TryCreate(text.Trim(), UriKind.Absolute, out var url) && Dlsite.IsHost(url.Host) ? Dlsite.IdFromUrl(url) : DlsiteLookup.IdIn(text);

    private static string DlsiteBusyText(bool isResting) =>
        isResting ? "DLsite が混んでいるので、しばらく休んでいます。あとで試してください" : "DLsite につながりませんでした。あとで試してください";

    /// <summary>右クリックの「情報を調べる…」。本は <see cref="LookUpBookAsync"/>、品番のある動画は <see cref="LookUpVideoAsync"/>。1 曲ずつの作品なら、入っているフォルダーを先に調べ、合えばまとめるかを聞く。</summary>
    [RelayCommand]
    internal async Task LookUpDlsiteWorkAsync(WorkRow? row)
    {
        row ??= SelectedWork;
        if (row is not null && HasVideoCode(row.Work))
        {
            await LookUpVideoAsync(row.Work);
            return;
        }
        if (row is not null && DlsiteBookShelf.IsBook(row.Work))
        {
            await LookUpBookAsync(row.Work);
            return;
        }
        if (row is not { Work: { Kind: MediaKind.Audio } work } || _dlsiteInfo is not { } info)
            return;
        await ReadDlsiteSubjectsAsync(CancellationToken.None);
        var subjects = _dlsiteSubjects.Where(s => s.Works.Any(w => w.Id == work.Id)).ToList(); // フォルダー → 曲の順
        if (subjects.Count == 0)
        {
            StatusText = $"「{row.Title}」は調べられません（名前が短いか、音楽フォルダーの曲です）";
            return;
        }
        DlsiteInfo? found = null;
        foreach (var subject in subjects)
        {
            found = info.Get(subject.Key);
            if (found is null or { State: DlsiteInfoState.NotFound })
            {
                StatusText = $"「{subject.Name}」を DLsite で調べています…";
                found = await info.LookUpAsync(subject, SearchesAdultFloor, CancellationToken.None);
                StatusText = "";
                if (found is null)
                {
                    StatusText = DlsiteBusyText(info.IsResting);
                    return;
                }
            }
            if (subject.Kind == DlsiteSubjectKind.Folder && found.IsUsed)
            {
                ShowDlsiteCards();
                if (GroupAlbums([new(work.RootId, subject.Folder!, subject.Works.Count, found)]) is { } grouping)
                    await grouping;
                return;
            }
            if (found.IsUsed || found.Choices.Count > 0)
                break;
        }
        if (found is not null)
            await ChooseDlsiteWorkAsync(info, found);
        ShowDlsiteCards();
    }

    // ---- 1 曲ずつの作品をまとめる ----

    /// <summary>ホームの「まとめられる音声作品」: 一覧から選んだフォルダーを、1 つずつの作品にする。</summary>
    internal Task GroupAlbumsAsync() => Albums() is { Count: > 0 } albums && GroupAlbums(albums) is { } grouping ? grouping : Task.CompletedTask;

    private Task? GroupAlbums(IReadOnlyList<AlbumChoice> albums)
    {
        if (_dialogs.PickAlbums(albums) is not { } answer)
            return null;
        if (answer.ForgetOthers && _dlsiteInfo is { } info)
            foreach (var album in albums.Where(a => !a.IsPicked))
                info.Put(album.Info with { KeepTracks = true });
        ShowDlsiteCards();
        return SetAlbumsAsync([.. albums.Where(a => a.IsPicked)]);
    }

    /// <summary>フォルダーで 1 作品にして、そのフォルダーだけを走査し直す。元に戻すと、1 曲ずつに戻る。</summary>
    private async Task SetAlbumsAsync(IReadOnlyList<AlbumChoice> albums)
    {
        if (albums.Count == 0)
            return;
        var before = await Task.Run(() =>
        {
            var policies = _library.GetFolderPolicies();
            return albums.Select(a => policies.Own(a.RootId, a.Folder) ?? new FolderSetting(a.RootId, a.Folder, null, null)).ToList();
        });
        var name = albums.Count == 1 ? $"「{albums[0].Title}」" : $"{albums.Count:N0} つの音声作品";
        if (await SetFoldersAsync([.. before.Select(s => s with { Grouping = FolderGrouping.Whole })]) is { } error)
        {
            StatusText = error;
            return;
        }
        PushUndo(new UndoStep($"{name}の曲をまとめた", $"{name}を 1 曲ずつの作品に戻しました", () => SetFoldersAsync(before)));
        StatusText = $"{name}の曲をまとめました";
    }

    /// <summary>フォルダーの設定を書いて、そのフォルダーだけを走査し直す。できなかったら理由を返す。</summary>
    private async Task<string?> SetFoldersAsync(IReadOnlyList<FolderSetting> settings)
    {
        try
        {
            var scopes = settings.GroupBy(s => s.RootId).Select(g => (Root: _roots.FirstOrDefault(r => r.Root.Id == g.Key), Folders: (IReadOnlyCollection<string>)[.. g.Select(s => s.RelativePath)])).ToList();
            if (scopes.Any(s => s.Root is not { State: RootState.Online }))
                return "フォルダーのドライブにつながっていません";
            await Task.Run(() =>
            {
                foreach (var setting in settings)
                    _library.SetFolderSetting(setting);
                foreach (var (root, folders) in scopes)
                    _library.ScanFolders(root!, folders);
            });
            await MergeAsync(new WorksChange { Folders = [.. scopes.Select(s => (s.Root!.Root.Id, s.Folders))], Policies = true });
            await ReadDlsiteSubjectsAsync(CancellationToken.None);
            if (_dlsiteInfo is { } info)
                await ApplyDlsiteAsync(info);
            return null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SqliteException)
        {
            return $"まとめ方を変えられませんでした: {ex.Message}";
        }
    }
}
