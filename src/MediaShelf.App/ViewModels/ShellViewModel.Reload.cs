using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics.CodeAnalysis;
using System.IO;
using System.Reflection;
using System.Windows.Data;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using MediaShelf.App.Services;
using MediaShelf.Core.Catalog;
using MediaShelf.Core.Model;
using MediaShelf.Core.Platform;
using MediaShelf.Games;
using MediaShelf.Playback;

namespace MediaShelf.App.ViewModels;

/// <summary>DB から一覧を読み直して画面に出す、サムネイルを読む。</summary>
public sealed partial class ShellViewModel
{
    /// <summary>同時に作るサムネイルの数。</summary>
    private const int ThumbnailConcurrency = 3;
    private readonly LatestFirstGate _thumbnailGate = new(ThumbnailConcurrency, ThumbnailBudget.DefaultCapacity);

    /// <summary>読み込んだサムネイルを持っておく数の上限（2026-11-19。画面の外に出た古いものは手放し、また出たらディスクのキャッシュから読む）。</summary>
    private readonly ThumbnailBudget _thumbnailBudget = new(ThumbnailBudget.DefaultCapacity);

    /// <summary>同期で読み込む（画面書き出し用）。通常は ReloadAsync を使う。</summary>
    public void Reload()
    {
        Interlocked.Increment(ref _worksVersion);
        Apply(LoadSnapshot().Data);
    }

    /// <summary>
    /// 全部を読み直す。読んでいる間に別の読み直し・作品の差し替えが始まったら、読んだ内容は古いので読み直す
    /// （2026-11-08: 名前を変える前に始めた読み直しがあとから終わると、古い名前の一覧に戻り「見つかりません。再走査してください」になっていた）。
    /// </summary>
    public async Task ReloadAsync()
    {
        var version = Interlocked.Increment(ref _worksVersion);
        var shownIndex = Volatile.Read(ref _tagIndex);
        // 起動のキャッシュから出しているときは、キャッシュの形にして比べ、同じなら差し替えない（2026-11-12）
        var compare = IsShowingCachedWorks;
        // 一覧にまだ何も出ていないとき（キャッシュのない最初の起動など）だけ、読み込み中の印を出す
        using var loading = _allWorks.Count == 0 && !compare ? BeginLoading("ライブラリを読み込んでいます…") : null;
        // 2026-11-19: キャッシュを書いたあと DB に書き込みがなければ（DB の印が同じ）、全部を読み直さない
        if (compare && await CacheStillMatchesDatabaseAsync() && version == Volatile.Read(ref _worksVersion))
        {
            IsShowingCachedWorks = false;
            return;
        }
        var read = await Task.Run(() => ReadForReload(compare));
        while (version != Volatile.Read(ref _worksVersion))
        {
            version = Volatile.Read(ref _worksVersion);
            read = await Task.Run(() => ReadForReload(compare));
        }
        if (compare && SameAsCache(read.Bytes, read.Same, read.Token, shownIndex))
            return;
        IsShowingCachedWorks = false;
        Apply(read.Data, read.Rows);
        if (!compare)
            UpdateWorksCacheLater(read.Data.Item2, token: read.Token); // ふつうの読み直し（走査のあとなど）は、出してから裏でキャッシュを書き換える
    }

    /// <summary>一覧の作品を読み直す・差し替えるたびに増やす（読んでいる途中の読み直しに、内容が古くなったと知らせる）。</summary>
    private int _worksVersion;

    /// <summary>
    /// 変えた作品（お気に入り・タグ・年齢区分）だけを DB から読み直して一覧に反映し、同じ作品を選び直す。
    /// 全体を読み直さないので、20 万件規模でも待たない。
    /// 裏で情報が付いたとき・スマホから変えたときは select を false にし、選んでいるものを動かさない（整理の途中で、違う作品を消さないため）。
    /// </summary>
    internal async Task RefreshWorksAsync(IReadOnlyCollection<string> ids, bool select = true)
    {
        // タグの件数は DB で数えず（230 万件を数えると 1 秒）、差し替えた一覧から数える（2026-11-12）
        // 一覧の差し替えとタグの数え上げ（24 万件・タグ数百万個）も裏で行う。前は画面のスレッドで数え直していて、
        // ビューアでお気に入りを押すたびに一瞬止まっていた（2026-11-13 ユーザー指摘「お気に入りを押すと一瞬止まるのやめてほしい」）
        // 2026-11-20 フリーズ対策 #2: 今の画面の一覧は作り直さず、変えた作品の行をその場で差し替える（出る・出ない・並びが変わる作品だけを入れ直す）。
        // タブの件数も数え直さず、変えた作品の分だけ足し引きする（15 万件の画面で保存すると 150〜220 ms 止まっていた）
        var before = _allWorks;
        var (changes, tags, next, index) = await Task.Run(() =>
        {
            var read = _library.ListWorks(ids);
            _library.WithoutLocked(read); // 隠れるものを覚える（鍵を開けたときに戻す）
            var changes = Changes(before, read, locked: _library.LockedWorks());
            var next = ReplaceInOrder(before, changes);
            return (changes, _library.GetTagInfosWithoutCounts(), next, WorkTagIndex.Build(next));
        });
        Interlocked.Increment(ref _worksVersion);
        if (ReferenceEquals(before, _allWorks))
        {
            SetAllWorks(next, changes);
            Volatile.Write(ref _tagIndex, index);
        }
        else
        {
            // 裏で読んでいるあいだに一覧が変わった: 今の一覧で組み直して差し替える（数え上げは CurrentTagIndex がし直す）
            var gone = changes.Where(c => c.After is null).Select(c => c.Before!.Id).ToHashSet(StringComparer.Ordinal);
            changes = [.. Changes(_allWorks, [.. changes.Select(c => c.After).OfType<WorkSummary>()]), .. _allWorks.Where(w => gone.Contains(w.Id)).Select(w => new WorkChange(w, null))];
            SetAllWorks(ReplaceInOrder(_allWorks, changes), changes);
        }
        TagItems = MakeTagItems(CountTags(tags));
        RefreshTagFilters();
        RefreshMediaFilters();
        RefreshDiskRowValues(); // 2026-11-22: フォルダー画面のファイルの行にも、ライブラリの作品の年齢区分・タグを出し直す（行はそのまま）
        // 一覧・カードを作り直さず、選択も前のまま（同じ行・同じカード）なら選び直さない。中身で変わる文字だけ出し直す
        var chosen = select ? ids : SelectedWorkIds();
        var rebuilt = ApplyWorkChanges(changes);
        if (select ? rebuilt || !CanApplyByDiff || !SelectionStays(ids) : chosen.Count > 0 && rebuilt && !SelectionStays(chosen))
            RestoreSelection(chosen);
        else
            OnSelectedContentChanged();
        PublishLibrary(ids); // 2026-11-18: タブを分けた窓にも知らせる
    }

    /// <summary>ごみ箱へ移した作品を一覧から除く（全体を読み直さない）。タグの件数は、除いてから裏で数え直す。</summary>
    internal async Task RemoveWorksAsync(IReadOnlySet<string> ids)
    {
        List<WorkSummary> Gone(IReadOnlyList<WorkSummary> works) => [.. works.Where(w => ids.Contains(w.Id))];
        var before = _allWorks;
        var gone = await Task.Run(() => Gone(before)); // 全作品をたどるのは裏で（RefreshWorksAsync と同じ）
        if (!ReferenceEquals(before, _allWorks))
            gone = Gone(_allWorks); // 裏で探しているあいだに一覧が変わった
        var next = FirstIndexOf(ids);
        ChangeWorks([.. gone.Select(w => new WorkChange(w, null))]);
        OnSelectionChanged();
        SelectNextAfterRemoval(next);
        await RecountTagsAsync();
        PublishLibrary(ids); // 2026-11-18: タブを分けた窓にも知らせる
    }

    /// <summary>作品の一覧（全体と今の画面）を、変わった作品だけ直す（タブの件数もその分だけ足し引きする）。タグの件数は <see cref="RecountTagsAsync"/>。</summary>
    private void ChangeWorks(IReadOnlyList<WorkChange> changes)
    {
        Interlocked.Increment(ref _worksVersion);
        SetAllWorks(ReplaceInOrder(_allWorks, changes), changes);
        ApplyWorkChanges(changes);
    }

    private Task _tagRecount = Task.CompletedTask;

    /// <summary>今の一覧のタグの件数を、裏で数え直す。数えている間に一覧が変われば、数え直してから画面に出す（画面のスレッドでは数えない）。</summary>
    private Task RecountTagsAsync() => _tagRecount is { IsCompleted: false } running ? running : _tagRecount = CountAsync();

    private async Task CountAsync()
    {
        IReadOnlyList<WorkSummary> works;
        IReadOnlyList<TagInfo> tags;
        WorkTagIndex index;
        do
        {
            works = _allWorks;
            (tags, index) = await Task.Run(() => (_library.GetTagInfosWithoutCounts(), WorkTagIndex.Build(works)));
        }
        while (!ReferenceEquals(works, _allWorks));
        Volatile.Write(ref _tagIndex, index);
        TagItems = MakeTagItems(CountTags(tags));
        RefreshTagFilters();
        RefreshMediaFilters();
        if (IsTagsPage)
            ApplyFilter();
    }

    /// <summary>DB から全部を読む。Token は読む前に受け取った DB の印（キャッシュに書く。2026-11-19）。</summary>
    private ((IReadOnlyList<RootStatus>, IReadOnlyList<WorkSummary>, FolderPolicyResolver, IReadOnlyList<TagInfo>,
        IReadOnlyList<FolderFormat>) Data, string? Token) LoadSnapshot()
    {
        // 印は読む前に受け取る（読んでいる途中の書き込みでも印が消えるので、古い一覧に新しい印が付くことはない）
        var token = _library.BeginWorksSnapshot();
        Interlocked.Increment(ref _fullLoadCount);
        // 2026-11-29（ADR 0013）: 集めるで保存した音声作品を新着の整理に出すので、一覧を読む前に保存の記録を読み直す
        var roots = _library.GetRoots();
        RefreshReviewSaves(roots);
        // 2026-11-12 ユーザー指摘「音声のメディア別が崩れすぎてる」: ファイルが消えた作品（見つからない）は一覧に出さない。
        // フォルダーの名前を変えたあとの古いパスの作品が、自動のタグが付いているので消されずに残り、新しい作品の横に並んでいた（全体で約 9 万件）。
        // DB には残す（ファイルが戻れば同じ作品としてタグ・お気に入りごと戻る）。
        // 2026-11-12 ユーザー希望「全体的に動作を軽量化」: 見つからない作品は DB から読まない（そのタグが 230 万件のうち 200 万件あった）
        // 2026-12-17: なくなったフォルダーの作品も出さない。この一覧でキャッシュを書くときは DB の印を付けない（フォルダーが戻っても DB は変わらないので、次の起動で比べ直す）
        var works = _library.WithoutLocked(LibraryService.WithoutMissingFolders(_library.ListWorks(includeMissing: false), roots));
        if (roots.Any(r => r.State == RootState.Missing))
            token = null;
        var index = WorkTagIndex.Build(works); // 画面のスレッドで数えずに済むように
        Volatile.Write(ref _tagIndex, index);
        // タグの件数は DB で数えず、出す作品から数える（起動のキャッシュから出すときと同じ。見つからない作品の分を数えない）
        var counts = index.Counts.ToDictionary(c => TagNames.Key(c.Name), c => c.Count, StringComparer.Ordinal);
        return ((roots, works, _library.GetFolderPolicies(), _library.GetTagInfos(counts), _library.GetFolderFormats()), token);
    }

    /// <summary>ReloadAsync が裏でする分: DB から全部を読み、compare なら起動のキャッシュと比べ、違って差し替えるときの行を作っておく。</summary>
    private ((IReadOnlyList<RootStatus>, IReadOnlyList<WorkSummary>, FolderPolicyResolver, IReadOnlyList<TagInfo>,
        IReadOnlyList<FolderFormat>) Data, string? Token, byte[]? Bytes, bool Same, PreparedRows? Rows) ReadForReload(bool compare)
    {
        var (data, token) = LoadSnapshot();
        var bytes = compare ? CacheBytesOf(data.Item2) : null;
        var same = bytes is not null && _library.OpenedLocks.Count == 0 && MatchesCache(bytes); // 鍵を開けている間の一覧は、キャッシュ（鍵の作品を入れない）と違う
        return (data, token, bytes, same, same ? null : PrepareRows(data.Item1, data.Item2));
    }

    private void Apply((IReadOnlyList<RootStatus> Roots, IReadOnlyList<WorkSummary> Works, FolderPolicyResolver Policies, IReadOnlyList<TagInfo> Tags,
        IReadOnlyList<FolderFormat> Formats) data, PreparedRows? rows = null)
    {
        UiActivity.Mark("Apply"); // 2026-11-20 フリーズ対策の見張り（全体の読み直しを画面に出す。フォルダーの有無も見る）
        FolderFormatList = data.Formats;
        if (!_roots.Select(r => r.CurrentPath).SequenceEqual(data.Roots.Select(r => r.CurrentPath)))
            ResetDiskTree(); // 2026-11-13: フォルダー画面の左のツリーの「登録したフォルダー」
        _roots = data.Roots;
        RestartRootWatchers(); // 2026-11-22: 登録したフォルダーの変化を見張る
        MissingFoldersChanged();
        RefreshMediaRows(); // 対象フォルダーの表示はルートの名前を使う
        _allWorks = data.Works;
        _worksRead = true;
        RaisePageTabs(); // v0.66.0: タブの件数
        WorksChanged?.Invoke();
        _policies = data.Policies;
        RefreshFolderListRows();
        ResetDiskTreeIfFoldersChanged(); // 2026-11-22: 左のツリーの「登録したフォルダー」はメディアの対象フォルダーと新着の整理
        // v1.4.2: 読み込み済みのサムネイルは、同じ作品（場所と大きさが同じ）の新しい行に引き継ぐ（全部を読み直してもカードがちらつかない）
        _thumbnailCarry = _rowCache.Values
            .Where(r => r.LoadedThumbnail is not null)
            .ToDictionary(r => r.Work.Id, r => (r.Work, r.LoadedThumbnail!));
        _thumbnailBudget.Clear(); // 引き継いだ絵は、新しい行に渡したときに数え直す（持っている数は上限のまま）
        ReplaceRows(rows); // 2026-12-15: 裏で作っておいた行を使う（前は空にして、出すときに全部作っていた）
        TagItems = MakeTagItems(data.Tags); // v0.69.0: 代表の作品（カードの絵）を選ぶので、作品と一覧の行を作り直してから
        if (_location.RootId is { } rootId && rootId != FolderLocation.Disk && _roots.All(r => r.Root.Id != rootId))
            _location = FolderLocation.Top;
        RefreshRootRows();
        OnPropertyChanged(nameof(HasNoRoots));
        RefreshTagFilters();
        RefreshMediaFilters();
        BuildDestinations(); // v0.79.0: 新着の整理の入れる先（ルートの名前・フォルダーの扱いを使う）
        ApplyFilter();
        RefreshRecommend();
        RefreshLibrarySetup();
        RefreshCollections();
        RefreshStats();
        IndexContentSoon(TimeSpan.FromMinutes(5));
        PublishLibrary(); // 2026-11-18: タブを分けた窓にも知らせる（全体）
    }

    /// <summary>全部を読み直す前に読み込んであったサムネイル（作品の Id ごと。RowFor で新しい行に渡したら消す）。</summary>
    private Dictionary<string, (WorkSummary Work, System.Windows.Media.ImageSource Image)> _thumbnailCarry = [];

    /// <summary>表示された項目のサムネイルをバックグラウンドで作る（UI スレッドでデコードしない）。通り過ぎて順番が来なかったものは、また出たときに読む。</summary>
    private async Task LoadThumbnailAsync(WorkRow row)
    {
        try
        {
            await MakeThumbnailAsync(row);
        }
        catch (OperationCanceledException)
        {
            row.AskThumbnailAgain();
        }
    }

    private async Task MakeThumbnailAsync(WorkRow row)
    {
        if (_thumbnails is not { } thumbnails)
            return;
        var work = row.Work;
        if (IsLoose(work) && work.Unit == WorkUnit.File)
        {
            // ライブラリの外のファイル（v1.13.0）はパスと更新日時でサムネイルを作る
            var stamp = work.UpdatedAt.Ticks.ToString(System.Globalization.CultureInfo.InvariantCulture);
            ShowThumbnail(row, await ReadThumbnailAsync(() => thumbnails.LoadCachedFile(work.SourcePath, stamp), () => thumbnails.MakeFile(work.SourcePath, stamp)));
        }
        else if (RootPathOf(row) is { } rootPath)
        {
            ShowThumbnail(row, await ReadThumbnailAsync(() => thumbnails.LoadCached(work), () => thumbnails.Make(work, rootPath)));
        }
    }

    /// <summary>
    /// 作ってあるものはすぐ出す。元のファイルを読んで作るものは、動画を見ている間は動画に譲る。
    /// あとから頼まれたものを先に読み、待ちきれないほどたまったら古いものから OperationCanceledException でやめる。
    /// </summary>
    internal async Task<System.Windows.Media.Imaging.BitmapSource?> ReadThumbnailAsync(Func<System.Windows.Media.Imaging.BitmapSource?> cached,
        Func<System.Windows.Media.Imaging.BitmapSource?> make)
    {
        while (true)
        {
            if (!await _thumbnailGate.EnterAsync())
                throw new OperationCanceledException();
            try
            {
                if (await Task.Run(cached) is { } ready)
                    return ready;
                if (!IsAnyVideoWatched)
                    return await Task.Run(make);
            }
            finally
            {
                _thumbnailGate.Release();
            }
            if (!await _sparingGate.EnterAsync()) // 1 つずつ、動画の先読みに余裕があるときだけ、低い優先度で読む
                throw new OperationCanceledException();
            try
            {
                while (Watched is { } player && !await Task.Run(() => player.HasReadAhead(SpareSeconds)))
                    await Task.Delay(300);
                if (IsAnyVideoWatched)
                    return await Task.Run(() => BackgroundIo.Run(make));
            }
            finally
            {
                _sparingGate.Release();
            }
            // 待っている間に動画を閉じた: ふつうの速さに戻す
        }
    }

    /// <summary>これだけ先まで読んであれば、その間にほかのファイルを 1 つ読んでも動画は止まらない。</summary>
    private const double SpareSeconds = 20;
    private readonly LatestFirstGate _sparingGate = new(1, ThumbnailBudget.DefaultCapacity);

    private PlayerViewModel? Watched => (Group?.Shells ?? [this]).FirstOrDefault(s => s.IsWatchingVideo)?.Player;

    private bool IsAnyVideoWatched => Watched is not null;

    /// <summary>表示中の全項目のサムネイルを同期で読み込む（画面書き出し用）。</summary>
    public void LoadAllThumbnails() => LoadThumbnailsNow(Works);

    internal void LoadThumbnailsNow(IEnumerable<WorkRow> rows)
    {
        if (_thumbnails is null)
            return;
        foreach (var row in rows)
            ShowThumbnail(row, IsLoose(row.Work) ? _thumbnails.LoadFile(row.Work.SourcePath, row.Work.UpdatedAt.Ticks.ToString(System.Globalization.CultureInfo.InvariantCulture))
                : RootPathOf(row) is { } rootPath ? _thumbnails.Load(row.Work, rootPath) : null);
    }
}
