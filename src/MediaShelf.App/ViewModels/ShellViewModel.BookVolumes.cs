using CommunityToolkit.Mvvm.Input;
using MediaShelf.Reading;

namespace MediaShelf.App.ViewModels;

// 巻ごとの書庫をまとめた書庫は 1 巻ずつ開き、ほかの巻はサイドバーの見ている作品の下に枝で出す（ADR 0012。2026-11-29 ユーザー希望
// 「rar で複数入った書庫がある場合は、その巻だけビュワーを開いて残りはサイドバーで枝分かれさせて他の巻をひらけるようにして」）。
// 巻の情報はビューアが持つ（ViewerViewModel.Volumes）ので、タブにしまったビューアにもついて回る。
public sealed partial class ShellViewModel
{
    /// <summary>枝の表紙を読む巻の数の上限（それより後ろの巻は種類のアイコンのまま）。</summary>
    private const int MaxVolumeCovers = 200;

    /// <summary>枝の表紙を縮めて読む幅（表示は 22 px。高 DPI でもぼやけない大きさ）。</summary>
    private const int VolumeCoverWidth = 72;

    /// <summary>サイドバーで、見ている作品の行の下に枝で出す巻（まとめた書庫の巻を開いているときだけ）。</summary>
    public IReadOnlyList<BookVolumeItem> ViewerVolumes => ShownVolumes?.Items ?? [];

    /// <summary>巻を枝で出す作品の ID（サイドバーで、この作品の行の下にだけ出す）。</summary>
    public string? ViewerVolumesOwner => ShownVolumes?.WorkId;

    /// <summary>左の一覧に枝で出す巻（音声の画面の後ろにある本の巻は、出さない・選ばない）。</summary>
    private BookVolumeSet? ShownVolumes => IsContentsOpen ? null : Viewer?.Volumes;

    /// <summary>
    /// 本のビューアを作る。巻ごとの書庫をまとめた書庫（読める巻が 2 つ以上）なら、page（書庫の全体での番号）を含む巻だけを開き、
    /// ほかの巻はサイドバーの枝に出す。library: ライブラリの作品（続きから・しおり・一覧の前後の作品を使う）。
    /// </summary>
    private ViewerViewModel CreateBookViewer(WorkRow row, IPageSource source, int page, IReadOnlyList<int> bookmarks, bool library)
    {
        if (source is NestedArchivePageSource { Volumes.Count: > 1 } bundle)
        {
            ViewerViewModel volumeViewer;
            BookVolumeSet set;
            try
            {
                set = new BookVolumeSet(bundle, row.Work.Id, library ? bookmarks : []);
                var volume = bundle.VolumeOf(page);
                volumeViewer = CreateVolumeViewer(row, set, volume, page - bundle.Volumes[volume].FirstPage, library);
            }
            finally
            {
                bundle.Dispose(); // 開いた分を返す（取り出した巻は、巻のビューアを閉じるまで残る）
            }
            _ = LoadVolumeCoversAsync(set);
            return volumeViewer;
        }
        var viewer = new ViewerViewModel(row.DisplayName, source, isBook: true, _readerOptions, page);
        WireBookViewer(viewer, row, library);
        if (library)
            viewer.LoadBookmarks(bookmarks);
        return viewer;
    }

    /// <summary>まとめた書庫の volume 巻目だけのビューア（page は巻の中の番号）。</summary>
    private ViewerViewModel CreateVolumeViewer(WorkRow row, BookVolumeSet set, int volume, int page, bool library)
    {
        var info = set.Bundle.Volumes[volume];
        var source = set.Bundle.OpenVolume(volume);
        ViewerViewModel viewer;
        try
        {
            viewer = new ViewerViewModel($"{row.DisplayName} › {set.Items[volume].Label}", source, isBook: true, _readerOptions,
                Math.Clamp(page, 0, info.PageCount - 1))
            {
                Volumes = set,
                PageOffset = info.FirstPage,
            };
        }
        catch
        {
            source.Dispose();
            throw;
        }
        set.SetCurrent(volume);
        WireBookViewer(viewer, row, library);
        if (library)
            viewer.LoadBookmarks(set.Bookmarks.Where(p => p >= info.FirstPage && p < info.FirstPage + info.PageCount).Select(p => p - info.FirstPage));
        return viewer;
    }

    /// <summary>本のビューアの知らせをつなぐ（読み方の設定はいつも、続きから・しおり・前後の作品はライブラリの作品だけ）。</summary>
    private void WireBookViewer(ViewerViewModel viewer, WorkRow row, bool library)
    {
        viewer.OptionsChanged += options =>
        {
            _readerOptions = options;
            SaveSettings();
        };
        if (library)
        {
            var work = row.Work;
            viewer.PageChanged += _ => SaveProgress(work, viewer);
            viewer.BookmarkChanged += (page, on) =>
            {
                var bookPage = viewer.PageOffset + page;
                if (viewer.Volumes is { } set && !(on ? set.Bookmarks.Add(bookPage) : set.Bookmarks.Remove(bookPage)))
                    return; // 変わっていない
                SaveBookmark(work, bookPage, on);
            };
        }
        // ライブラリの外のファイルは、まとめた書庫の中の巻だけを移る（一覧の前後の作品へは移らない。前と同じ）
        if (library || viewer.Volumes is not null)
            viewer.VolumeRequested += delta => _ = OpenVolumeAsync(delta);
    }

    /// <summary>サイドバーの枝で巻を選んだ: その巻を開く。</summary>
    [RelayCommand]
    private void OpenViewerVolume(BookVolumeItem? item)
    {
        if (item is not null)
            ShowViewerVolume(item.Index);
    }

    /// <summary>
    /// サイドバーの枝の巻の右クリック「名前の変更…」（2026-12-01。ADR 0015。2026-12-01 ユーザー希望「MediaShelf内のサイドバーから巻の削除や名前変更もできるようにしたい」）。
    /// まとめた zip の中の名前を変え、書庫を開き直して見ていた巻を出す。
    /// </summary>
    [RelayCommand]
    private async Task RenameViewerVolumeAsync(BookVolumeItem? item)
    {
        if (_rewritingBundle || item is null || !CanEditVolumes(out var row))
            return;
        var current = System.IO.Path.GetFileNameWithoutExtension(item.Name);
        var extension = System.IO.Path.GetExtension(item.Name);
        var name = _dialogs.PromptRename($"巻「{item.Label}」の名前を変更", current, extension,
            input => new Services.RenamePreview(input == current ? "" : MediaShelf.Organizing.WorkFileOperations.ValidateName(input.Trim()),
                input == current ? [] : [$"{item.Name}  →  {input.Trim()}{extension}"]));
        if (name is null || name == current)
            return;
        var roots = _roots;
        var work = row.Work;
        var error = await RewriteBundleAsync(row, IsVolumeFolderWork(work) ? "巻の名前を変えています…" : "巻の名前を変えています（zip を書き直しています）…",
            () => _library.RenameBookVolume(work, roots, item.Name, name.Trim() + extension),
            item.IsCurrent ? name.Trim() + extension : ViewerVolumes[Viewer!.Volumes!.Current].Name, samePage: true);
        StatusText = error is null ? $"巻の名前を「{name.Trim()}」に変えました" : $"巻の名前を変えられませんでした: {error}";
    }

    // ---- 巻の複数選択（2026-12-19 ユーザー希望「漫画の巻数を複数選択できるようにしてほしい」） ----
    // 選び方は作品の一覧と同じ（丸・Ctrl・Shift）。作品の選択と同時には持たない（Delete の相手を 1 つに決めるため）。

    public bool HasVolumePicks => ShownVolumes?.Picked.Count > 0;

    /// <summary>左の一覧で、作品か巻を選んでいる（見出しの「解除」・Esc）。</summary>
    public bool HasAnyPicks => HasPicks || HasVolumePicks;

    /// <summary>左の一覧の見出しの「3 件を選択中」「3 巻を選択中」。</summary>
    public string SidebarPickText => HasVolumePicks ? $"{Viewer!.Volumes!.Picked.Count:N0} 巻を選択中" : PickText;

    /// <summary>巻の右クリックの「削除」（選んだ巻が 2 つ以上なら数を出す）。</summary>
    public string VolumeDeleteText => Viewer?.Volumes?.Picked.Count is > 1 and var count ? $"{count:N0} 巻を削除（ごみ箱へ）" : "削除（ごみ箱へ）";

    /// <summary>名前の変更は 1 巻ずつ。</summary>
    public bool CanRenameVolume => !(Viewer?.Volumes?.Picked.Count > 1);

    /// <summary>丸・Ctrl+クリック: 開いている巻を変えずに、選択に足す・外す。</summary>
    public void ToggleVolumePick(BookVolumeItem item) => ChangeVolumePicks(set => set.TogglePick(item));

    /// <summary>Shift+クリック: 起点（最後に選んだ巻、なければ開いている巻）からその巻までを選ぶ。</summary>
    public void PickVolumeRange(BookVolumeItem item) => ChangeVolumePicks(set => set.PickRange(item));

    /// <summary>巻の右クリック: 選択に入っていない巻なら選択を外し、その巻だけを相手にする（エクスプローラーと同じ）。</summary>
    public void PickVolumeForMenu(BookVolumeItem item)
    {
        if (!item.IsPicked)
            ChangeVolumePicks(set => set.ClearPicks());
    }

    private void ChangeVolumePicks(Action<BookVolumeSet> change)
    {
        if (Viewer?.Volumes is not { } set)
            return;
        change(set);
        if (set.Picked.Count > 0 && HasPicks)
        {
            _picked.Clear();
            _pickAnchor = null;
            SyncPickMarks();
        }
        NotifyVolumePicks();
    }

    private void NotifyVolumePicks()
    {
        OnPropertyChanged(nameof(HasVolumePicks));
        OnPropertyChanged(nameof(HasAnyPicks));
        OnPropertyChanged(nameof(SidebarPickText));
        OnPropertyChanged(nameof(VolumeDeleteText));
        OnPropertyChanged(nameof(CanRenameVolume));
    }

    private bool _rewritingBundle;

    /// <summary>
    /// サイドバーの枝の巻の右クリック「削除」と、巻を選んでいるときの Delete（2026-12-01。ADR 0015）。item が選択に入っているか null なら、選んだ巻すべて。
    /// まとめた zip から巻を取り出してごみ箱へ移し（ごみ箱から戻せる）、書庫を開き直す。
    /// </summary>
    [RelayCommand]
    private async Task DeleteViewerVolumeAsync(BookVolumeItem? item)
    {
        if (_rewritingBundle || Viewer?.Volumes is not { } set)
            return;
        var targets = item is { IsPicked: false } ? [item] : set.Picked;
        if (targets.Count == 0 || !CanEditVolumes(out var row))
            return;
        var rest = set.Items.Except(targets).ToList();
        if (rest.Count == 0)
        {
            StatusText = "すべての巻は消せません（作品ごと削除してください）";
            return;
        }
        var name = targets.Count == 1 ? $"巻「{targets[0].Label}」" : $"{targets.Count:N0} 巻";
        const int listed = 20;
        List<string> details = [.. targets.Take(listed).Select(t => $"巻: {t.Name}（{t.Detail}）")];
        if (targets.Count > listed)
            details.Add($"ほか {targets.Count - listed:N0} 巻");
        if (targets.Count > 1)
            details.Add($"合わせて {WorkRow.FormatSize(targets.Sum(t => t.Size))}");
        var quick = IsVolumeFolderWork(row.Work);
        details.Add($"作品: {row.Title}");
        if (!quick)
            details.Add("先に巻を 1 つずつの zip に分けるので、大きい漫画は数分かかります（次からはすぐ消せます）");
        if (!_dialogs.Confirm($"{name}を削除しますか？", "巻の zip をごみ箱へ移します（ごみ箱から戻せます）。", details, "削除"))
            return;
        // 開いている巻を消したら、次に残る巻（なければ前の巻）を出す
        var shown = rest.FirstOrDefault(i => i.Index >= set.Current) ?? rest[^1];
        var roots = _roots;
        var work = row.Work;
        List<string> names = [.. targets.Select(t => t.Name)];
        var error = await RewriteBundleAsync(row, quick ? $"{name}を削除しています…" : $"{name}を削除しています（巻を 1 つずつの zip に分けています）…",
            () => _library.DeleteBookVolumes(work, roots, names), shown.Name, shown.IsCurrent);
        StatusText = error is null ? $"{name}をごみ箱へ移しました" : $"巻を削除できませんでした: {error}";
        if (error is not null)
            _dialogs.ShowInfo($"{name}を削除できませんでした", error, [$"作品: {row.Title}"]); // 長くかかるので、状態欄だけだと消えたと思ってしまう
    }

    /// <summary>
    /// 見ている zip を書き直す。巻が無圧縮の zip はビューアが開いたまま読んでいて、Windows が入れ替えを拒むので、その間だけビューアを閉じて幕を出す。
    /// 済んだら shown の巻で（失敗したら前に見ていた巻で）開き直す。shown が見ていた巻（samePage）なら、ページも同じ。change の返す理由を返す。
    /// </summary>
    private async Task<string?> RewriteBundleAsync(WorkRow row, string message, Func<string?> change, string shown, bool samePage)
    {
        var viewer = Viewer!;
        var (before, page) = (viewer.Volumes!.Items[viewer.Volumes.Current].Name, viewer.CurrentPage);
        var (list, label) = (_viewerList, _viewerListLabel);
        _rewritingBundle = true;
        ViewedHoldingText = message;
        IsViewedHolding = true;
        try
        {
            CloseViewed();
            HideHoverPreview();
            foreach (var tab in ScreenTabs.Where(t => t.Viewer?.Work?.Work.Id == row.Work.Id)) // ほかのタブの同じ漫画も、古い zip を掴んでいる
                DisposeParkedViewer(tab);
            var open = _viewerOpen;
            string? error;
            using (BeginLoading(message))
            {
                await _progressSave;
                error = await Task.Run(change);
                row = await RefreshVolumeWorkAsync(row);
            }
            if (open != _viewerOpen || IsVideoOpen)
                return error; // 待つ間に、ほかの作品を開いた
            (_viewerList, _viewerListLabel) = (list, label);
            await ReopenVolumesAsync(row, error is null ? shown : before, samePage || error is not null ? page : 0);
            return error;
        }
        finally
        {
            IsViewedHolding = false;
            ViewedHoldingText = RenamingText;
            _rewritingBundle = false;
        }
    }

    private static bool IsVolumeFolderWork(MediaShelf.Core.Catalog.WorkSummary work) => Services.LibraryService.IsVolumeFolder(work);

    /// <summary>
    /// 巻を変えた作品を走査し直して、新しい行を返す（大きさ・スマホのページの数を合わせる。zip をフォルダーにほどいたときは、作品の場所と単位も変わっている）。
    /// 走査できなければ今の行のまま（次の走査で合う）。
    /// </summary>
    private async Task<WorkRow> RefreshVolumeWorkAsync(WorkRow row)
    {
        var id = row.Work.Id;
        try
        {
            if (await Task.Run(() => _library.ListWorks([id]).FirstOrDefault()) is not { } now || _roots.FirstOrDefault(r => r.Root.Id == now.RootId) is not { } root)
                return row;
            // 作品のフォルダーならそのフォルダーだけ、zip なら入っているフォルダー
            var folder = now.Unit == MediaShelf.Core.Model.WorkUnit.Folder ? now.SourcePath : System.IO.Path.GetDirectoryName(now.SourcePath) ?? "";
            if (folder.Length == 0)
                return row;
            IReadOnlyCollection<string> scope = [folder];
            if (await Task.Run(() => _library.ScanFolders(root, scope)) is not null)
                await MergeScannedAsync([(root, scope)]);
            return _allWorks.FirstOrDefault(w => w.Id == id) is { } fresh ? RowFor(fresh) : row;
        }
        catch (Exception ex) when (ex is System.IO.IOException or UnauthorizedAccessException or Microsoft.Data.Sqlite.SqliteException)
        {
            return row;
        }
    }

    /// <summary>まとめた zip の巻を変えられるか（ライブラリの作品で、保管のフォルダーでなく、zip のとき）。</summary>
    private bool CanEditVolumes(out WorkRow row)
    {
        row = _viewerWork!;
        if (Viewer?.Volumes is null || _viewerWork is null)
            return false;
        if (IsLoose(row.Work))
        {
            StatusText = "ライブラリの外のファイルの巻は変えられません";
            return false;
        }
        if (row.Work.IsKept)
        {
            StatusText = $"「{row.Title}」は保管フォルダーの作品なので、巻を変えません";
            return false;
        }
        if (!IsVolumeFolderWork(row.Work) && !string.Equals(System.IO.Path.GetExtension(row.Work.SourcePath), ".zip", StringComparison.OrdinalIgnoreCase))
        {
            StatusText = "巻の名前の変更・削除は、まとめた漫画だけできます（rar・7z は書き換えられません）";
            return false;
        }
        return true;
    }

    /// <summary>巻を変えたあと、書庫を開き直して volumeName の巻の page（巻の中の番号）を出す（その巻がなければ続きの巻）。</summary>
    private async Task ReopenVolumesAsync(WorkRow row, string volumeName, int page)
    {
        await OpenBookAsync(row);
        if (_viewerWork?.Work.Id != row.Work.Id || Viewer?.Volumes is not { } set || set.Items.FirstOrDefault(i => i.Name == volumeName) is not { } target)
            return;
        set.LastPages[target.Index] = page;
        if (target.Index == set.Current)
            Viewer.PagePosition = page;
        else
            ShowViewerVolume(target.Index);
    }

    /// <summary>
    /// 開いている書庫の別の巻へ移る（取り出し直さない。この間に開いた巻なら、最後に見ていたページから）。
    /// まとめた書庫の巻を開いていなければ false。page は巻の中のページ（スマホで読んだ所へ移るとき。続きからは書き直さない）。
    /// </summary>
    private bool ShowViewerVolume(int volume, int? page = null)
    {
        if (Viewer is not { Volumes: { } set } current || _viewerWork is not { } row || volume < 0 || volume >= set.Items.Count)
            return false;
        if (volume == set.Current)
            return true;
        set.LastPages[set.Current] = current.CurrentPage;
        var library = !IsLoose(row.Work);
        var viewer = CreateVolumeViewer(row, set, volume, page ?? set.LastPages.GetValueOrDefault(volume), library);
        ++_viewerOpen; // 読み込み中のほかの作品は、あとから開かない
        _viewerLoadingId = null;
        BeginViewedSwap();
        current.Dispose(); // 前の巻を返す（書庫は、開いた巻が使っている間は閉じない）
        Attach(viewer);
        Viewer = viewer;
        SetViewerCurrent(row);
        EndViewedSwap();
        if (page is not null)
            return true;
        if (library)
            SaveProgress(row.Work, viewer);
        Note($"「{row.Title}」{VolumeText(viewer)}を開きました");
        return true;
    }

    /// <summary>「の 第02巻（2 / 4 巻）」（まとめた書庫の巻を開いていなければ空）。</summary>
    private static string VolumeText(ViewerViewModel viewer) =>
        viewer.Volumes is { } set ? $"の {set.Items[set.Current].Label}（{set.Current + 1} / {set.Items.Count} 巻）" : "";

    /// <summary>枝の巻の表紙を、上から順に裏で読む（ビューアを閉じて書庫を閉じたらやめる）。</summary>
    private static async Task LoadVolumeCoversAsync(BookVolumeSet set)
    {
        foreach (var item in set.Items.Take(MaxVolumeCovers))
        {
            try
            {
                item.Thumbnail = await Task.Run(() => set.ReadCover(item.Index, VolumeCoverWidth));
            }
            catch (ObjectDisposedException)
            {
                return;
            }
        }
    }
}
