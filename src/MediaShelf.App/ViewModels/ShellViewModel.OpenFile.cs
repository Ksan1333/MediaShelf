using System.IO;
using MediaShelf.App.Services;
using MediaShelf.Core.Catalog;
using MediaShelf.Core.Model;
using MediaShelf.Core.Platform;
using MediaShelf.Reading;

namespace MediaShelf.App.ViewModels;

/// <summary>
/// ほかのアプリ（Hiroi など）から渡されたファイル・フォルダーを開く（<c>--open-file &lt;パス&gt;</c>。v1.13.0）。
/// ライブラリの作品ならその作品をふつうに開き、ライブラリの外ならライブラリには足さずにそのファイルだけを見る・再生する
/// （2026-11-10 ユーザー決定「その場で再生」）。
/// </summary>
public partial class ShellViewModel
{
    /// <summary>ライブラリの外のファイルを開いたときの作品の RootId（DB にはない。続きからや最後に開いた日時は残さない）。</summary>
    public const string LooseRootId = "loose:";

    /// <summary>ライブラリの外のファイルを開いた作品か。</summary>
    public static bool IsLoose(WorkSummary work) => work.RootId == LooseRootId;

    /// <summary>
    /// パスのファイル・フォルダーを開く。ライブラリの作品はその作品を、外のものはそのファイルだけを開く。
    /// libraryLoading は起動直後の一覧の読み込み（20 万件では 10 秒以上かかる）。外のファイルはそれを待たずにすぐ開き、
    /// ライブラリのファイルは読み込み終わってから開く（2026-11-10 ユーザー指摘「MediaShelfは開かれるけどビュワーが開かない」）。
    /// </summary>
    public async Task OpenFileAsync(string path, Task? libraryLoading = null)
    {
        // ほかのアプリ・エクスプローラーから開いたときは情報の欄を出さない（v1.14.1。2026-11-11 ユーザー希望「動画を開くと情報が出てくるけど出ないでほしい」）
        (_openingFile, _openedFromResults) = (true, false);
        try
        {
            await OpenFileCoreAsync(path, libraryLoading);
        }
        finally
        {
            _openingFile = false;
        }
        ShowWorkInfo = false;
    }

    /// <summary>ほかのアプリから渡されたファイルを開いている途中（情報の欄を出さない）。</summary>
    private bool _openingFile;

    private async Task OpenFileCoreAsync(string path, Task? libraryLoading)
    {
        string full;
        try
        {
            full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            StatusText = $"開けないパスです: {path}";
            return;
        }
        var name = Path.GetFileName(full);
        var (isFile, isFolder) = await _drives.QueryAsync(() => File.Exists(full) ? (true, false) : (false, Directory.Exists(full)));
        if (!isFile && !isFolder)
        {
            StatusText = $"「{name}」が見つかりません";
            return;
        }
        // テキストは、作品の中のファイルでも、その文字を読む
        if (isFile && WorkContentsViewModel.IsTextFile(full))
        {
            await ShowTextAsync(full);
            return;
        }
        using var loading = BeginLoading($"「{name}」を開いています…");
        // メディアのファイル（画像・動画・音声・ZIP・PDF）は、同じフォルダーのメディアをすべて、エクスプローラーの窓と同じ順に左の一覧へ並べて開く
        // （2026-11-21 ユーザー希望「エクスプローラーなどから直接メディアクリックして開いた場合は純粋に同じフォルダにあるメディアをすべて表示する形式にして。
        // 並び順はエクスプローラーに準拠する」。前は種類ごと・同じ投稿の画像だけを並べていた）
        if (isFile && MediaCategories.Contains(FileClassifier.Classify(full)))
        {
            if (libraryLoading is { IsCompleted: false } && LibraryService.IsInRoots(full, await Task.Run(_library.GetRoots)))
            {
                StatusText = $"ライブラリを読み込んでいます。読み込み終わったら「{name}」を開きます";
                await libraryLoading;
            }
            await OpenWithFolderMediaAsync(full);
            return;
        }
        if (libraryLoading is { IsCompleted: false })
        {
            var roots = await Task.Run(_library.GetRoots);
            if (!LibraryService.IsInRoots(full, roots))
            {
                await OpenLooseAsync(full, withSiblings: true);
                return;
            }
            StatusText = $"ライブラリを読み込んでいます。読み込み終わったら「{name}」を開きます";
            await libraryLoading;
        }
        if (LibraryService.FindWorkByPath(full, _allWorks, _roots) is { } work)
        {
            var row = RowFor(work);
            if (Works.Contains(row))
                SelectedItem = row;
            // 画像は、同じ投稿の画像だけを名前順に並べ、前後へ送れるようにして左の一覧にも出す
            // （2026-11-10 ユーザー指摘「スライドできない」「同じ投稿のみを開いてほしいのと、サイドバーでもだしてほしい」）
            if (IsImageFile(work) && RootPathOf(row) is not null)
            {
                var (images, label) = ImagesBeside(work);
                OpenImages(row, images, label);
                return;
            }
            // ファンサイトの形式で束ねた投稿は、左の一覧に同じフォルダーの投稿を並べる（選ぶとその投稿を開く。2026-11-11 ユーザー決定）。
            // 動画・マンガは同じフォルダーの動画・マンガを並べる（v1.14.1。2026-11-11 ユーザー希望「そのフォルダの動画全部表示」「マンガも…同じフォルダのを全部出してほしい」）
            var (siblings, siblingLabel) = work.Unit == WorkUnit.Group ? (PostsBeside(work), "同じフォルダーの投稿") : WorksBeside(work);
            await OpenAsync(row);
            if (siblings is { Count: > 1 } && ActionWork?.Work.Id == work.Id)
            {
                (_viewerList, _viewerListLabel) = (siblings, siblingLabel);
                UpdateViewerItems();
            }
            return;
        }
        await OpenLooseAsync(full, withSiblings: true);
    }

    /// <summary>外から開いたときに、同じフォルダーから並べるメディアの種類。</summary>
    private static readonly FileCategory[] MediaCategories =
        [FileCategory.Image, FileCategory.Video, FileCategory.Audio, FileCategory.Archive, FileCategory.Pdf];

    /// <summary>エクスプローラーの窓の表示の順を待つ長さ（応えなければ名前の順にする）。</summary>
    private static readonly TimeSpan ExplorerOrderTimeout = TimeSpan.FromSeconds(1.5);

    /// <summary>
    /// 外から開いたメディアのファイルを、同じフォルダーのメディアすべてを左の一覧に並べて開く。
    /// ライブラリにある 1 ファイルの作品はその作品として（続きから・しおりも使う）、ほかはライブラリの外のファイルとして開く。
    /// </summary>
    private async Task OpenWithFolderMediaAsync(string path)
    {
        // 2026-11-23 フリーズ対策（crash.log の「画面の停止の場所」: 完全バックアップ中に動画を開いて 24〜31 秒止まった。LooseRow の FileInfo.Exists）:
        // ライブラリの外のファイルの行（大きさ・日時をディスクに聞く）は裏で作る。HDD が混んでいても画面は止めない
        var (allWorks, roots) = (_allWorks, _roots);
        var (paths, loose) = await Task.Run(() =>
        {
            var paths = FolderMediaBeside(path);
            var library = allWorks.Count == 0 ? [] : LibraryService.FileWorksInFolder(Path.GetDirectoryName(path)!, allWorks, roots);
            var loose = paths.Append(path).Distinct(StringComparer.OrdinalIgnoreCase).Where(p => !library.ContainsKey(p))
                .ToDictionary(p => p, p => LooseRow(p, isFolder: false, LooseKindOf(p)), StringComparer.OrdinalIgnoreCase);
            return (paths.Select(p => (p, library.GetValueOrDefault(p))).ToList(), loose);
        });
        var rows = paths.Select(p => p.Item2 is { } work ? RowFor(work) : loose[p.p]).ToList();
        var opened = rows.Find(r => string.Equals(FullPathOf(r), path, StringComparison.OrdinalIgnoreCase));
        if (opened is null)
        {
            opened = loose.GetValueOrDefault(path) ?? LooseRow(path, isFolder: false, LooseKindOf(path));
            rows.Insert(0, opened);
        }
        if (Works.Contains(opened))
            SelectedItem = opened;
        await OpenWithListAsync(opened, rows, "同じフォルダーのメディア");
    }

    /// <summary>作品か、ライブラリの外のファイルの行を開く。左の一覧と前後の作品は rows の並び（opened を含む）。</summary>
    internal async Task OpenWithListAsync(WorkRow opened, IReadOnlyList<WorkRow> rows, string label)
    {
        // 開く処理は、開く作品が入っている絞った一覧をそのまま使う（KeptViewerList）
        (_viewerList, _viewerListLabel) = (rows, label);
        if (IsLoose(opened.Work))
            await OpenLooseAsync(opened.Work.SourcePath);
        else
            await OpenAsync(opened);
        if (!IsMediaListVisible)
            (_viewerList, _viewerListLabel) = (null, ""); // ビューア・動画で開かなかった（音声・既定のアプリ）
        else
            UpdateViewerItems();
    }

    /// <summary>行のファイルのフルパス（ライブラリの作品はルートと合わせる。ドライブがなければ null）。</summary>
    private string? FullPathOf(WorkRow row) =>
        IsLoose(row.Work) ? row.Work.SourcePath : RootPathOf(row) is { } root ? Path.Combine(root, row.Work.SourcePath) : null;

    /// <summary>ライブラリの外のファイルの種類（ZIP・PDF はマンガ）。</summary>
    private static MediaKind LooseKindOf(string path) => FileClassifier.Classify(path) switch
    {
        FileCategory.Image => MediaKind.Image,
        FileCategory.Video => MediaKind.Video,
        FileCategory.Audio => MediaKind.Audio,
        _ => MediaKind.Manga,
    };

    /// <summary>
    /// ファイルと同じフォルダーにあるメディア（画像・動画・音声・ZIP・PDF）すべてのフルパス。
    /// 順は、そのフォルダーを出しているエクスプローラーの窓の表示の順（並べ方・グループもその窓のまま）。窓がなければエクスプローラーと同じ名前の順。
    /// </summary>
    public static List<string> FolderMediaBeside(string path, Func<string, string?, IReadOnlyList<string>?>? viewOrder = null)
    {
        var folder = Path.GetDirectoryName(path)!;
        List<string> files;
        try
        {
            files = Directory.EnumerateFiles(folder).Where(p => MediaCategories.Contains(FileClassifier.Classify(p))).ToList();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return [path];
        }
        var byName = ExplorerOrder.Sort(files, Path.GetFileName);
        var view = (viewOrder ?? ((f, file) => MediaShelf.Platform.ExplorerViewOrder.Read(f, file, ExplorerOrderTimeout)))(folder, path);
        if (view is null)
            return byName;
        // 窓の順に並べ、窓に出ていないもの（隠しファイル・窓を読んだあとにできたものなど）は名前の順で後ろに足す
        var actual = files.ToDictionary(p => p, p => p, StringComparer.OrdinalIgnoreCase);
        var ordered = new List<string>(files.Count);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var p in view)
        {
            if (actual.TryGetValue(p, out var file) && seen.Add(file))
                ordered.Add(file);
        }
        ordered.AddRange(byName.Where(seen.Add));
        return ordered;
    }

    /// <summary>ライブラリの動画・マンガと同じフォルダーにある、同じ種類の作品と左の一覧の見出し（動画・マンガ以外は null）。</summary>
    private (List<WorkRow>? Rows, string Label) WorksBeside(WorkSummary work)
    {
        Func<WorkRow, bool>? same = work.Kind switch
        {
            MediaKind.Video => IsInAppVideo,
            MediaKind.Manga => r => r.Work.Kind == MediaKind.Manga && CanOpenInApp(r.Work) && RootPathOf(r) is not null,
            _ => null,
        };
        if (same is null)
            return (null, "");
        var folder = Path.GetDirectoryName(work.SourcePath) ?? "";
        var rows = _allWorks
            .Where(w => w.RootId == work.RootId && string.Equals(Path.GetDirectoryName(w.SourcePath) ?? "", folder, StringComparison.OrdinalIgnoreCase))
            .Order(WorkOrdering.Comparer) // 2026-11-20: 一覧・フォルダー画面と同じエクスプローラーの順
            .Select(RowFor)
            .Where(same)
            .ToList();
        return (rows, work.Kind == MediaKind.Video ? "同じフォルダーの動画" : "同じフォルダーのマンガ");
    }

    /// <summary>ライブラリの外のファイルと同じフォルダーにある、同じ種類のファイル（動画・音声 / ZIP・PDF）の行と見出し。</summary>
    private static (List<WorkRow> Rows, string Label) LooseFilesBeside(string path, MediaKind kind)
    {
        FileCategory[] categories = kind switch
        {
            MediaKind.Video => [FileCategory.Video],
            MediaKind.Audio => [FileCategory.Audio],
            _ => [FileCategory.Archive, FileCategory.Pdf],
        };
        List<string> files;
        try
        {
            files = ExplorerOrder.Sort(Directory.EnumerateFiles(Path.GetDirectoryName(path)!)
                .Where(p => categories.Contains(FileClassifier.Classify(p))), Path.GetFileName); // 2026-11-20: エクスプローラーと同じ名前の順
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            files = [path];
        }
        var label = kind switch
        {
            MediaKind.Video => "同じフォルダーの動画",
            MediaKind.Audio => "同じフォルダーの音声",
            _ => "同じフォルダーのマンガ",
        };
        return (files.Select(p => LooseRow(p, isFolder: false, kind)).ToList(), label);
    }

    /// <summary>
    /// 左の一覧で選んだ・前後へ移ったライブラリの外のファイルを開く（左の一覧は絞ったまま）。
    /// フォルダー画面の一覧の画像は、一覧の画像を一覧の並びのまま前後へ送る（2026-11-20 ユーザー指摘「ギャラリーの並びとビュワーの一覧の並びが一致しない」。
    /// 前は同じ投稿・同じフォルダーの画像を名前順に並べ直していた）。
    /// </summary>
    private Task OpenLooseRowAsync(WorkRow row)
    {
        if (IsFolderMode && _viewerList is null && IsImageFile(row.Work) && ViewedSource.FirstOrDefault(r => r.Work.Id == row.Work.Id) is { } listed)
        {
            OpenImages(listed);
            return Task.CompletedTask;
        }
        return OpenLooseAsync(row.Work.SourcePath);
    }

    /// <summary>テキストのファイルを、アプリの画面の上に重ねて読む（2026-12-19 ユーザー「mdやtxtファイルのようなテキスト形式もアプリ内で確認できるようにしたい」）。</summary>
    private async Task ShowTextAsync(string path)
    {
        var name = Path.GetFileName(path);
        TextFile? text;
        using (BeginLoading($"「{name}」を開いています…"))
            text = await Task.Run(() => TextFile.Read(path));
        if (text is null)
        {
            StatusText = $"「{name}」を読めませんでした";
            return;
        }
        Note($"「{name}」を開きました");
        if (_dialogs.ShowText(text))
            await OpenOutsideAsync(path, name, null);
    }

    /// <summary>withSiblings: ほかのアプリから開いたとき、同じフォルダーの同じ種類のファイルを左の一覧に並べる。</summary>
    private async Task OpenLooseAsync(string path, bool withSiblings = false)
    {
        // 続けて別のものを開いたら、先に頼んだ読み込みが後から出て置き換えないようにする
        var open = ++_viewerOpen;
        _viewerLoadingId = null;
        var isFolder = await _drives.QueryAsync(() => Directory.Exists(path));
        if (open != _viewerOpen)
            return;
        var category = isFolder ? FileCategory.Other : FileClassifier.Classify(path);
        if (!isFolder && WorkContentsViewModel.IsTextFile(path))
        {
            await ShowTextAsync(path);
            return;
        }
        // 外から開いた同じフォルダーのメディアの一覧の中の画像: 一覧の画像を一覧の並びのまま前後へ送る（2026-11-21）
        if (category == FileCategory.Image && _viewerList?.FirstOrDefault(r => IsLoose(r.Work) && string.Equals(r.Work.SourcePath, path, StringComparison.OrdinalIgnoreCase)) is { } listed)
        {
            OpenImages(listed);
            Note(StatusText + "・ライブラリの外のファイル");
            return;
        }
        if (category == FileCategory.Image)
        {
            // 同じ投稿の画像（なければ同じフォルダーの画像）を名前順に並べ、開いた画像から前後へ送れるようにして左の一覧にも出す
            // 2026-11-23 フリーズ対策: 行（ファイルの大きさ・日時をディスクに聞く）も裏で作る
            var (post, label) = await Task.Run(() =>
            {
                var (paths, label) = ImagesBeside(path);
                return (paths.Select(p => LooseRow(p, isFolder: false, MediaKind.Image)).ToList(), label);
            });
            if (open != _viewerOpen)
                return;
            var opened = post.Find(r => string.Equals(r.Work.SourcePath, path, StringComparison.OrdinalIgnoreCase)) ?? post[0];
            OpenImages(opened, post, label);
            Note(StatusText + "・ライブラリの外のファイル");
            return;
        }
        var (images, media) = isFolder
            ? await Task.Run(() => FolderContents(path))
            : category switch
            {
                FileCategory.Video or FileCategory.Audio => (new List<string>(), new List<string> { path }),
                _ => (new List<string>(), new List<string>()),
            };
        var kind = images.Count > 0 || category is FileCategory.Archive or FileCategory.Pdf ? MediaKind.Manga
            : media.Any(p => FileClassifier.Classify(p) == FileCategory.Video) ? MediaKind.Video
            : media.Count > 0 ? MediaKind.Audio
            : MediaKind.Mixed;
        var row = await _drives.QueryAsync(() => LooseRow(path, isFolder, kind));
        if (open != _viewerOpen)
            return;
        var title = row.Title;

        if (kind is MediaKind.Video or MediaKind.Audio && _players is not null)
        {
            var items = media.Select(p => new PlaylistItem(p, isFolder ? Path.GetRelativePath(path, p).Replace(Path.DirectorySeparatorChar.ToString(), " / ", StringComparison.Ordinal)
                : title)).ToList();
            if (StartPlayer(row, items, 0, 0, _ => null))
            {
                Note($"「{title}」を再生します（ライブラリの外のファイル）");
                if (withSiblings && !isFolder)
                    await ListLooseSiblingsAsync(row);
            }
            return;
        }
        string? inAppError = null;
        if (kind is MediaKind.Image or MediaKind.Manga)
        {
            var (source, error) = await Task.Run(() => OpenLooseBook(path, category, images));
            if (open != _viewerOpen)
            {
                if (source is not null)
                    _ = Task.Run(source.Dispose);
                return;
            }
            if (source is not null)
            {
                ShowLooseViewer(row, source);
                if (withSiblings && !isFolder)
                    await ListLooseSiblingsAsync(row);
                return;
            }
            if (category is not (FileCategory.Archive or FileCategory.Pdf))
            {
                StatusText = $"「{title}」をアプリ内で開けません: {error}";
                return;
            }
            inAppError = error;
        }
        await OpenOutsideAsync(path, title, inAppError);
    }

    /// <summary>アプリ内で開けない形式（と、画像の入っていない書庫）は既定のアプリで開く（2026-11-20 フリーズ対策 #3: 確かめと起動は裏で）。</summary>
    private async Task OpenOutsideAsync(string path, string title, string? inAppError) =>
        StatusText = await _drives.QueryAsync(() => _opener.Open(path)) switch
        {
            OpenResult.Opened => $"「{title}」を開きました",
            OpenResult.NotFound => $"「{title}」が見つかりません",
            OpenResult.Blocked => "実行ファイルは開きません",
            // 既定のアプリが MediaShelf 自身（2026-11-28: 開き直しをくり返さない）
            OpenResult.SelfAssociated => SelfAssociatedText(title, inAppError),
            _ => $"「{title}」を開けませんでした",
        };

    /// <summary>既定のアプリが MediaShelf なので、既定のアプリでは開かなかったときの文（2026-11-28）。</summary>
    private static string SelfAssociatedText(string title, string? inAppError) =>
        (inAppError is { Length: > 0 } ? $"「{title}」をアプリ内で開けません（{inAppError}）。" : $"「{title}」は既定のアプリで開けません。")
        + "既定のアプリが MediaShelf なので、右クリックの「プログラムから開く…」でほかのアプリを選んでください";

    /// <summary>開いたライブラリの外のファイルと同じフォルダーのファイルを、左の一覧に並べる（2 つ以上あるとき）。</summary>
    private async Task ListLooseSiblingsAsync(WorkRow row)
    {
        var (rows, label) = await Task.Run(() => LooseFilesBeside(row.Work.SourcePath, row.Work.Kind));
        if (rows.Count < 2 || ActionWork?.Work.Id != row.Work.Id)
            return;
        (_viewerList, _viewerListLabel) = (rows, label);
        UpdateViewerItems();
    }

    /// <summary>ライブラリの外のファイル・フォルダーの作品の行（DB にはない）。</summary>
    private static WorkRow LooseRow(string path, bool isFolder, MediaKind kind)
    {
        var name = Path.GetFileName(path);
        var title = name; // ファイルは拡張子まで出す（2026-11-11 ユーザー希望「ファイル名を表示するときは基本的に拡張子まですべて表示してほしい」）
        var info = isFolder ? null : new FileInfo(path);
        var work = new WorkSummary("loose:" + path, LooseRootId, path, isFolder ? WorkUnit.Folder : WorkUnit.File, kind, title,
            AgeRating.Unrated, false, null, Availability.Online, info is { Exists: true } ? info.Length : 0,
            info is { Exists: true } ? info.LastWriteTimeUtc : DateTime.UtcNow);
        return new WorkRow(work, "ライブラリの外", RootState.Online);
    }

    /// <summary>
    /// 投稿の名前（ファイル名の末尾の「_番号」を除いたもの）。Hiroi は 1 つの投稿の画像を「日付-タイトル_1.png」「_2.png」…と保存する
    /// （X は「日付-ツイートID_1.jpg」）。番号がなければファイル名のまま。
    /// </summary>
    public static string PostKey(string path)
    {
        var stem = Path.GetFileNameWithoutExtension(path);
        if (FolderFormats.PixivSaved(stem) is { } pixiv)
            return pixiv.Key; // pixiv は「日付-題_p0.jpg」
        var match = System.Text.RegularExpressions.Regex.Match(stem, @"^(.+)_\d+$");
        return match.Success ? match.Groups[1].Value : stem;
    }

    /// <summary>
    /// 画像と一緒に並べる画像と、左の一覧の見出し。同じ投稿（ファイル名の末尾の「_番号」を除いた名前が同じ）の画像が 2 枚以上あればその投稿だけ、
    /// なければ同じフォルダーの画像すべて（エクスプローラーと同じ名前の順。2026-11-20 まで自然順。2026-11-11 ユーザー指摘「pngを開いたらその一枚しか出ない。そのフォルダなら全て一覧に表示してほしい」）。
    /// </summary>
    public static (List<string> Images, string Label) ImagesBeside(string image)
    {
        var all = ImagesIn(Path.GetDirectoryName(image)!);
        var key = PostKey(image);
        var post = all.Where(p => string.Equals(PostKey(p), key, StringComparison.OrdinalIgnoreCase)).ToList();
        if (post.Count > 1)
            return (post, "同じ投稿の画像");
        return (all.Count > 0 ? all : [image], "同じフォルダーの画像");
    }

    /// <summary>フォルダーの直下の画像（2026-11-20: エクスプローラーと同じ名前の順）。読めなければ空。</summary>
    private static List<string> ImagesIn(string folder)
    {
        try
        {
            return [.. ExplorerOrder.Sort(Directory.EnumerateFiles(folder).Where(p => FileClassifier.Classify(p) == FileCategory.Image), Path.GetFileName)];
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return [];
        }
    }

    /// <summary>ライブラリの画像の作品と一緒に並べる作品（<see cref="ImagesBeside(string)"/> と同じ決まり）。</summary>
    private (List<WorkRow> Images, string Label) ImagesBeside(WorkSummary work)
    {
        var folder = Path.GetDirectoryName(work.SourcePath) ?? "";
        var all = _allWorks
            .Where(w => w.RootId == work.RootId && IsImageFile(w)
                && string.Equals(Path.GetDirectoryName(w.SourcePath) ?? "", folder, StringComparison.OrdinalIgnoreCase))
            .Order(WorkOrdering.Comparer)
            .ToList();
        var key = PostKey(work.SourcePath);
        var post = all.Where(w => string.Equals(PostKey(w.SourcePath), key, StringComparison.OrdinalIgnoreCase)).ToList();
        return post.Count > 1 ? (post.Select(RowFor).ToList(), "同じ投稿の画像") : (all.Select(RowFor).ToList(), "同じフォルダーの画像");
    }

    /// <summary>束ねた投稿と同じフォルダーにある、アプリ内で開ける作品（一覧と同じエクスプローラーの順）。</summary>
    private List<WorkRow> PostsBeside(WorkSummary work)
    {
        var folder = Path.GetDirectoryName(work.SourcePath) ?? "";
        return OpenableRows(_allWorks
            .Where(w => w.RootId == work.RootId
                && string.Equals(Path.GetDirectoryName(w.SourcePath) ?? "", folder, StringComparison.OrdinalIgnoreCase))
            .Order(WorkOrdering.Comparer)
            .Select(RowFor));
    }

    /// <summary>フォルダーの中の画像と、動画・音声（下のフォルダーも。浅い階層から自然順）。</summary>
    private static (List<string> Images, List<string> Media) FolderContents(string folder)
    {
        List<string> files;
        try
        {
            files = Directory.EnumerateFiles(folder, "*", new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = FileAttributes.System }) // 読めないフォルダーがあっても、ほかは出す
                .OrderBy(p => p.Count(c => c == Path.DirectorySeparatorChar))
                .ThenBy(p => p, NaturalStringComparer.Instance)
                .ToList();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return ([], []);
        }
        var images = files.Where(p => FileClassifier.Classify(p) == FileCategory.Image).ToList();
        var media = files.Where(p => FileClassifier.Classify(p) == FileCategory.Video)
            .Concat(files.Where(p => FileClassifier.Classify(p) == FileCategory.Audio))
            .ToList();
        return (images, media);
    }

    private static (IPageSource? Source, string? Error) OpenLooseBook(string path, FileCategory category, List<string> images)
    {
        try
        {
            return category switch
            {
                FileCategory.Archive => (BookArchive.Open(path), null), // ZIP・RAR・7z（2026-11-28）
                FileCategory.Pdf => (PdfPageSource.Open(path), null),
                _ => images.Count == 0 ? (null, "画像がありません")
                    : (new FilePageSource(images, images.Select(p => Path.GetFileName(p)).ToList()), null),
            };
        }
        catch (ReadingException ex)
        {
            return (null, ex.Message);
        }
    }

    /// <summary>ライブラリの外の ZIP・PDF・画像のフォルダーをビューアで開く（続きから・しおり・次の作品は使わない。まとめた書庫の中の巻へは移れる）。</summary>
    private void ShowLooseViewer(WorkRow row, IPageSource source)
    {
        ++_viewerOpen;
        _viewerLoadingId = null;
        BeginViewedSwap();
        var kept = KeptViewerList(row); // 同じフォルダーのマンガの中で移るなら、左の一覧は絞ったまま（v1.14.1）
        if (IsVideoOpen)
            StopPlayer();
        DisposeViewer();
        (_viewerList, _viewerListLabel) = kept;
        // 巻ごとの書庫をまとめた書庫は、最初の巻だけを開き、ほかの巻はサイドバーの枝に出す（ADR 0012）
        var viewer = CreateBookViewer(row, source, 0, [], library: false);
        Attach(viewer);
        _viewerWork = row;
        Viewer = viewer;
        LeaveContents();
        SetViewerCurrent(row);
        EndViewedSwap();
        Note($"「{row.Title}」{VolumeText(viewer)}を開きました（ライブラリの外のファイル）");
    }
}
