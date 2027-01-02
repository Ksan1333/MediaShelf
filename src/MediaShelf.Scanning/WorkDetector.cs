using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using MediaShelf.Core.Catalog;
using MediaShelf.Core.Model;
using MediaShelf.Scanning.Naming;

namespace MediaShelf.Scanning;

/// <summary>
/// 走査結果から作品の候補を作る。種類は名前（RJ 等）だけで決めず、中身の構成で決める（§5.2）。
/// 迷うものは NeedsReview にする。名前の読み取り（作者・日付・ID 等）はパターン辞書（<see cref="NameParser"/>）で行う。
/// 決定（2026-10-28 ユーザー）: 画像は常に 1 枚 = 1 項目（写真）。RJ で始まるフォルダー（[RJ…] を含む）は 1 作品。
/// </summary>
public static partial class WorkDetector
{
    /// <param name="isMusicFolder">ルートからの相対パスが音楽フォルダー（受け継ぐ）の中か。中の音声は 1 曲ずつの作品にする（v0.25.0）。</param>
    /// <param name="formatOf">ルートからの相対パスに効くフォルダーの形式の名前の型（形式がなければ null。v0.44.0）。</param>
    /// <param name="groupingOf">ルートからの相対パスに効くまとめ方と、それを付けたフォルダー（なし・おまかせは null。v0.55.0）。</param>
    /// <param name="scanFormats">作品にする新しい形式（メディアの拡張子に入れたものだけ。なしは作らない。v0.56.0）。</param>
    public static IReadOnlyList<WorkCandidate> Detect(ScannedDirectory root, NameParser? parser = null, Func<string, bool>? isMusicFolder = null,
        Func<string, IReadOnlyList<Regex>?>? formatOf = null, Func<string, GroupingAt?>? groupingOf = null, ScanFormats? scanFormats = null)
    {
        parser ??= new NameParser();
        var output = new List<WorkCandidate>();
        var context = new VisitContext(isMusicFolder ?? (_ => false), formatOf ?? (_ => null), groupingOf ?? (_ => null), scanFormats ?? ScanFormats.None);
        Visit(root, isRoot: true, output, context);
        return output.Select(WithThumbnail).Select(work => WithNames(work, parser)).ToList();
    }

    private static WorkCandidate WithNames(WorkCandidate work, NameParser parser)
    {
        var parsed = parser.Parse(work.SourcePath, work.Unit);
        // ZIP の中の作品名を題名にしたときはそれを使う（ID などの値はファイル名から読む）
        var zipTitle = work.Unit == WorkUnit.File && FileClassifier.Classify(work.SourcePath) == FileCategory.Archive
            && work.Title != Path.GetFileNameWithoutExtension(work.SourcePath);
        // ファイルの束（v0.44.0）は束の名前から頭の日付を除いた部分を題名にする
        var title = zipTitle ? work.Title : work.Unit == WorkUnit.Group ? FolderFormats.TitleOf(Path.GetFileName(work.SourcePath)) : parsed.Title;
        return work with { Title = title, Facts = parsed.Facts };
    }

    /// <summary>
    /// 音声の ZIP の名前が「RJ01234567」のように番号だけのときは、中の一番上のフォルダー（作品名）を題名にする。
    /// 番号は名前の読み取り（P11）で外部 ID として残る。
    /// </summary>
    /// <summary>番号だけの名前（RJ01234567.zip など）の書庫。音声なら、中の作品のフォルダーの名前を題名にしている（ZipTitle）。</summary>
    public static bool IsBareIdArchive(string path) =>
        FileClassifier.Classify(path) == FileCategory.Archive && BareIdPattern().IsMatch(Path.GetFileNameWithoutExtension(path));

    private static string? ZipTitle(ScannedFile file, MediaKind kind) =>
        kind == MediaKind.Audio && file.Zip?.RootFolder is { Length: > 0 } inner
        && BareIdPattern().IsMatch(Path.GetFileNameWithoutExtension(file.Name))
            ? inner
            : null;

    /// <summary>サムネイルの元を決める。表紙があれば最優先。ゲーム ZIP・混在は作らない（種類のアイコンを表示）。</summary>
    private static WorkCandidate WithThumbnail(WorkCandidate work)
    {
        // 浅い階層を優先（「おまけ\特典.mp4」より「本編.mp4」）
        CandidateAsset? First(AssetRole role) => work.Assets
            .Where(a => a.Role == role)
            .OrderBy(a => a.RelativePath.Count(c => c == '\\'))
            .ThenBy(a => a.Ordinal)
            .FirstOrDefault();
        WorkCandidate Use(CandidateAsset? asset, ThumbnailMode mode) =>
            asset is null ? work : work with { ThumbnailPath = asset.RelativePath, ThumbnailMode = mode };

        // 音声の作品は、ほかの作品を紹介するフォルダーの画像（表紙の名前でも）を使わない
        if (work.Kind == MediaKind.Audio && work.Unit == WorkUnit.Folder)
        {
            if (AudioCover(work) is { } audioCover)
                return Use(audioCover, ThumbnailMode.Image);
        }
        else if (First(AssetRole.Cover) is { } cover)
            return Use(cover, ThumbnailMode.Image);
        // 既定のアプリで開く形式のファイル（v0.56.0）は Windows のサムネイル
        if (work.Unit == WorkUnit.File && FileClassifier.Classify(work.SourcePath) == FileCategory.Other)
            return Use(work.Assets.FirstOrDefault(a => a.RelativePath == work.SourcePath), ThumbnailMode.Shell);
        // HTML5 ゲーム（v0.56.0）は中の画像（なければ HTML のアイコン）
        if (work.Reason == HtmlGameReason)
            return First(AssetRole.Image) is { } picture ? Use(picture, ThumbnailMode.Image) : Use(First(AssetRole.Executable), ThumbnailMode.Icon);

        return work.Kind switch
        {
            MediaKind.Image => Use(First(AssetRole.Image), ThumbnailMode.Image),
            MediaKind.Manga when First(AssetRole.BookArchive) is { } zip => Use(zip, ThumbnailMode.ZipFirstImage),
            MediaKind.Manga when First(AssetRole.BookPdf) is { } pdf => Use(pdf, ThumbnailMode.Shell),
            // 画像の束・投稿のフォルダー（v0.50.0 からマンガ）は最初の画像
            MediaKind.Manga => Use(First(AssetRole.Image), ThumbnailMode.Image),
            MediaKind.Video => Use(First(AssetRole.Video), ThumbnailMode.Shell),
            MediaKind.Audio when AudioCover(work) is { } image => Use(image, ThumbnailMode.Image),
            // 音声の ZIP は中のイラスト（なければ種類のアイコン）
            MediaKind.Audio when work.Unit == WorkUnit.File && FileClassifier.Classify(work.SourcePath) == FileCategory.Archive
                => Use(First(AssetRole.AudioTrack), ThumbnailMode.ZipFirstImage),
            MediaKind.Audio => Use(First(AssetRole.AudioTrack), ThumbnailMode.Shell),
            // EXE のアイコン。SWF・画像のない Flash は種類のアイコン（SWF には Windows のアイコンがない）
            MediaKind.Game when First(AssetRole.Image) is { } image && First(AssetRole.Executable) is { } main
                && FileClassifier.Classify(main.RelativePath) == FileCategory.Flash => Use(image, ThumbnailMode.Image),
            MediaKind.Game when First(AssetRole.Executable) is { } main && FileClassifier.Classify(main.RelativePath) == FileCategory.Flash => work,
            MediaKind.Game => Use(First(AssetRole.Executable), ThumbnailMode.Icon),
            // ファンサイトの ZIP だけの投稿（2026-11-13。ビューアで中を読む）は ZIP の中の最初の画像
            MediaKind.Mixed when work.Reason is PostGroupReason or PostFolderReason
                && work.Assets.FirstOrDefault(a => FileClassifier.Classify(a.RelativePath) == FileCategory.Archive) is { } archive
                => Use(archive, ThumbnailMode.ZipFirstImage),
            _ => work,
        };
    }

    /// <summary>
    /// 音声の作品の表紙にする画像（2026-11-12 ユーザー指摘「音声のメディア別が崩れすぎてる」）。
    /// ほかの作品を紹介するフォルダー（シリーズ続編情報・宣伝 など）の画像は使わない（別の作品のジャケットが表紙になっていた）。
    /// 表紙の名前（cover・ジャケット などで始まる）の画像、名前にパッケージ・ジャケット・表紙・pake・pkg などが入る画像を先に、「差分」の画像は後にし、あとは浅い順・並びの順。
    /// </summary>
    private static CandidateAsset? AudioCover(WorkCandidate work)
    {
        var root = work.Unit == WorkUnit.Folder ? work.SourcePath.TrimEnd('\\') + "\\" : "";
        return AudioCoverOf(work.Assets.Where(a => a.Role is AssetRole.Image or AssetRole.Cover).OrderBy(a => a.Role == AssetRole.Cover ? 0 : 1).ThenBy(a => a.Ordinal),
            a => a.RelativePath.StartsWith(root, StringComparison.OrdinalIgnoreCase) ? a.RelativePath[root.Length..] : a.RelativePath, a => a.Role == AssetRole.Cover);
    }

    /// <summary>音声の作品の画像から、表紙にするものを選ぶ（同じくらいなら、渡した順で先のもの）。</summary>
    /// <param name="innerPath">作品のフォルダーからの相対パス。</param>
    public static T? AudioCoverOf<T>(IEnumerable<T> pictures, Func<T, string> innerPath, Func<T, bool>? isCover = null) where T : class =>
        pictures.Select(p => (Picture: p, Inner: innerPath(p)))
            .Where(x => !(Path.GetDirectoryName(x.Inner) ?? "").Split('\\').Any(f => OtherWorksFolderPattern().IsMatch(f)))
            .OrderBy(x => isCover?.Invoke(x.Picture) == true ? 0 : 1)
            .ThenBy(x => JacketNamePattern().IsMatch(Path.GetFileNameWithoutExtension(x.Inner)) ? 0 : 1)
            .ThenBy(x => Path.GetFileNameWithoutExtension(x.Inner).Contains("差分", StringComparison.Ordinal) ? 1 : 0)
            .ThenBy(x => x.Inner.Count(c => c == '\\'))
            .Select(x => x.Picture)
            .FirstOrDefault();

    // ほかの作品の紹介: シリーズ続編情報 / 続編 / 他作品 / 宣伝 / 告知 / 新作 / おすすめ / 紹介
    [GeneratedRegex(@"シリーズ|続編|他作品|宣伝|告知|新作|おすすめ|オススメ|紹介")]
    private static partial Regex OtherWorksFolderPattern();

    // 表紙らしい名前: パッケージ / ジャケット / 表紙 / cover / jacket / package / pake / pkg
    [GeneratedRegex(@"パッケージ|ジャケット|表紙|cover|jacket|package|pake|pkg", RegexOptions.IgnoreCase)]
    private static partial Regex JacketNamePattern();

    private sealed record VisitContext(Func<string, bool> IsMusicFolder, Func<string, IReadOnlyList<Regex>?> FormatOf, Func<string, GroupingAt?> GroupingOf,
        ScanFormats Formats);

    private static void Visit(ScannedDirectory dir, bool isRoot, List<WorkCandidate> output, VisitContext context)
    {
        // 目印のある作品のフォルダーは、まとめ方・形式より先に見る（そのフォルダーだけを走査するときも作品にする）
        if (dir.RelativePath.Length > 0 && TryVolumeFolder(dir) is { } volumes)
        {
            output.Add(volumes);
            return;
        }
        // ルートと分類用フォルダー（10_video / @inbox 等）は作品にしない。音楽フォルダーの中はフォルダーを作品にまとめない
        var music = context.IsMusicFolder(dir.RelativePath);
        var templates = music ? null : context.FormatOf(dir.RelativePath);
        // 2026-12-15 ユーザー指摘「新着の整理で動画が…作者名のフォルダに入った状態になってる。中身を全部出す形にしてほしい」:
        // まとめ方（メディアのフォルダーに付けた「2 階層目のフォルダーを 1 作品」など）は整理したあとの置き方なので、外で付けたものは @tmp（新着）の中には使わない
        // （前は @tmp\作者 のフォルダーが丸ごと 1 作品になっていた）。@tmp の中は今の判定で、動画などはファイル 1 つで 1 作品になる
        if (!music && context.GroupingOf(dir.RelativePath) is { } grouping && (!IsInTemp(dir.RelativePath) || IsInTemp(grouping.From)))
        {
            VisitGrouped(dir, grouping, output, context, templates);
            return;
        }
        var canBeWork = !isRoot && !music && !CategoryFolderPattern().IsMatch(dir.Name);
        if (canBeWork && (TryFolderWork(dir, context.Formats)
            ?? (templates is null ? TryAuthorAudioWork(dir) ?? TryVersionedAudioWork(dir) ?? TryPartsAudioWork(dir) : TryPostFolder(dir, templates))) is { } work)
        {
            output.Add(work);
            return;
        }

        AddFileWorks(dir, output, music, templates, context.Formats);
        foreach (var sub in dir.Directories)
            Visit(sub, isRoot: false, output, context);
    }

    /// <summary>新着のフォルダー（@tmp）そのものか、その中か。</summary>
    public static bool IsInTemp(string relativePath) => relativePath.Replace('/', '\\').Split('\\')
        .Any(part => part.Equals(FolderPolicyResolver.TempFolderName, StringComparison.OrdinalIgnoreCase));

    public const string GroupedFolderReason = "まとめ方: フォルダー 1 つ";

    public const string GroupedLeafReason = "まとめ方: いちばん下のフォルダー";

    public const string GroupedNumberedReason = "まとめ方: 番号だけ違う名前";

    /// <summary>「名前＋番号」の既定の型（まとめ方の「番号だけ違う」で、フォルダーに形式がないとき）。</summary>
    private static readonly IReadOnlyList<Regex> DefaultNumbered =
        new[] { $"{FolderFormats.TitleToken}_{FolderFormats.NumberToken}", $"{FolderFormats.TitleToken} {FolderFormats.NumberToken}",
            $"{FolderFormats.TitleToken}-{FolderFormats.NumberToken}" }
        .Select(FolderFormats.Compile).OfType<Regex>().ToList();

    /// <summary>
    /// まとめ方の付いたフォルダーの中（v0.55.0。設計 §6.3。D16・D17）。今の判定（作品フォルダーの見分けなど）は使わず、チェックを上から順に当てる。
    /// 1. フォルダーが同じ: 付けたフォルダーから Depth 階層目（いちばん下なら、下にフォルダーのないフォルダー）を 1 作品。中のフォルダーの中身も含める。
    /// 2. 番号だけ違う名前: 形式の名前の型（なければ「名前_番号」など）に合う 2 つ以上のファイルを 1 作品。
    /// 3. 拡張子だけ違う名前: 主なファイルと、同じ名前の字幕・情報・画像を 1 作品（チェックがなければ 1 つずつ）。
    /// 4. 残りはファイル 1 つで 1 作品。
    /// </summary>
    private static void VisitGrouped(ScannedDirectory dir, GroupingAt at, List<WorkCandidate> output, VisitContext context,
        IReadOnlyList<Regex>? templates)
    {
        var grouping = at.Grouping;
        var level = Level(dir.RelativePath) - Level(at.From);
        if (grouping.Has(GroupingRules.Folder) && grouping.Depth switch
            {
                FolderGrouping.Self => level == 0 && dir.RelativePath.Length > 0,
                FolderGrouping.Leaf => level >= 1 && dir.Directories.Count == 0,
                _ => level == grouping.Depth,
            })
        {
            var files = new List<ScannedFile>();
            CollectFiles(dir, files);
            if (files.Count > 0)
            {
                files.Sort((a, b) => NaturalStringComparer.Instance.Compare(a.RelativePath, b.RelativePath));
                var assets = files.Select((f, i) => ToAsset(f, FolderRole(f), i)).ToList();
                var kind = grouping.Depth == FolderGrouping.Self ? WholeKind(dir, files) : GroupedKind(files);
                output.Add(new WorkCandidate(dir.RelativePath, WorkUnit.Folder, kind, dir.Name,
                    grouping.Depth == FolderGrouping.Leaf ? GroupedLeafReason : GroupedFolderReason, false, assets));
            }
            return;
        }

        var consumed = new HashSet<ScannedFile>();
        if (grouping.Has(GroupingRules.NumberedNames))
            consumed.UnionWith(AddGroupWorks(dir, output, templates ?? DefaultNumbered, minimum: templates is null ? 2 : 1));
        AddFileWorks(dir, output, music: false, templates: null, context.Formats, consumed, sidecars: grouping.Has(GroupingRules.ExtensionSiblings));
        foreach (var sub in dir.Directories)
            Visit(sub, isRoot: false, output, context);
    }

    /// <summary>巻を 1 つずつの zip で入れた作品のフォルダーの判定理由（ADR 0024）。</summary>
    /// <summary>
    /// 「このフォルダーで 1 作品」の種類。音声の作品と、名前を変えた・移した作品のフォルダーに付くので、ふつうの判定（TryFolderWork）と同じ順に見る。
    /// 音声の作品は、絵のほうが多くても音声にする。
    /// </summary>
    private static MediaKind WholeKind(ScannedDirectory dir, IReadOnlyList<ScannedFile> files)
    {
        var inner = dir;
        while (inner.Directories.Count == 1 && inner.Files.All(IsWrapperNoise))
            inner = inner.Directories[0];
        if (inner.Files.Any(f => f.Category == FileCategory.Executable))
            return MediaKind.Game;
        var (audio, video) = (files.Count(f => f.Category == FileCategory.Audio), files.Count(f => f.Category == FileCategory.Video));
        if (video > 0 && video >= audio && dir.Files.Any(f => IsBrowserPage(f.Name)))
            return MediaKind.Video;
        return audio > 0 ? MediaKind.Audio : video > 0 ? MediaKind.Video : GroupedKind(files);
    }

    public const string VolumeFolderReason = "巻を 1 つずつ入れたフォルダー";

    /// <summary>目印（<see cref="VolumeFolder.MarkerName"/>）のあるフォルダーで、すぐ下に巻の書庫があれば、フォルダーで 1 作品（漫画）。</summary>
    private static WorkCandidate? TryVolumeFolder(ScannedDirectory dir)
    {
        if (!dir.Files.Any(f => f.Name.Equals(VolumeFolder.MarkerName, StringComparison.OrdinalIgnoreCase))
            || !dir.Files.Any(f => f.Category == FileCategory.Archive))
            return null;
        var files = new List<ScannedFile>();
        CollectFiles(dir, files);
        files.RemoveAll(f => f.Name.Equals(VolumeFolder.MarkerName, StringComparison.OrdinalIgnoreCase));
        files.Sort((a, b) => NaturalStringComparer.Instance.Compare(a.RelativePath, b.RelativePath));
        var assets = files.Select((f, i) => ToAsset(f, f.Category == FileCategory.Archive ? AssetRole.BookArchive : FolderRole(f), i)).ToList();
        return new WorkCandidate(dir.RelativePath, WorkUnit.Folder, MediaKind.Manga, dir.Name, VolumeFolderReason, false, assets);
    }

    private static int Level(string relativePath)
    {
        var trimmed = relativePath.Replace('/', '\\').Trim('\\');
        return trimmed.Length == 0 ? 0 : trimmed.Count(c => c == '\\') + 1;
    }

    /// <summary>
    /// まとめ方で作ったフォルダーの作品の種類（中の主なファイルでいちばん多いもの）。EXE があればゲーム。
    /// 画像だけのフォルダーは画像（D19。画像ビューアで続けて見る）、ZIP・PDF が多ければドキュメント。
    /// </summary>
    private static MediaKind GroupedKind(IReadOnlyList<ScannedFile> files)
    {
        if (files.Any(f => f.Category == FileCategory.Executable))
            return MediaKind.Game;
        var counts = new (MediaKind Kind, int Count)[]
        {
            (MediaKind.Image, files.Count(f => f.Category == FileCategory.Image)),
            (MediaKind.Video, files.Count(f => f.Category == FileCategory.Video)),
            (MediaKind.Manga, files.Count(f => f.Category is FileCategory.Archive or FileCategory.Pdf)),
            (MediaKind.Audio, files.Count(f => f.Category == FileCategory.Audio)),
            (MediaKind.Game, files.Count(f => f.Category == FileCategory.Flash)),
        };
        var best = counts.MaxBy(c => c.Count);
        return best.Count > 0 ? best.Kind : MediaKind.Mixed;
    }

    public const string PostFolderReason = "投稿のフォルダー（フォルダーの形式）";

    public const string PostGroupReason = "名前の型に合うファイルの束（フォルダーの形式）";

    public const string PixivPostReason = "pixiv の 1 つの作品（ページごとの画像）";

    /// <summary>
    /// 形式のフォルダーの中で、下にフォルダーを持たないフォルダーは投稿 1 件（2026-10-30 ユーザー回答: 投稿はフォルダーに分けるか、名前の最後に番号）。
    /// ただし名前の型に合う投稿が 2 件以上並ぶフォルダー（作者のフォルダーに投稿のファイルが並ぶ形）はまとめず、ファイルを束ねる。
    /// </summary>
    private static WorkCandidate? TryPostFolder(ScannedDirectory dir, IReadOnlyList<Regex> templates)
    {
        if (dir.Directories.Count > 0 || dir.Files.Count == 0)
            return null;
        var matches = dir.Files
            .Select(f => FolderFormats.Match(templates, Path.GetFileNameWithoutExtension(f.Name)))
            .OfType<FormatMatch>()
            .ToList();
        var keys = matches.Select(m => m.Key).Distinct(StringComparer.OrdinalIgnoreCase).Count();
        if (keys >= 2)
            return null;
        // 日付の付いた投稿の名前が並ぶのは作者のフォルダー（投稿が 1 件だけでも、フォルダーではなく名前で束ねる。
        // v0.48.0: 親フォルダー＝作者の見出しで分けるため）
        if (matches.Any(m => m.Date is not null))
            return null;
        // 型に合う名前がなく、画像のない（動画・ZIP・音声・PDF だけの）フォルダーは、1 ファイルを 1 投稿にする
        // （v0.48.0。2026-10-30 ユーザー決定「中身で決める」: 作者のフォルダーに動画や ZIP が並ぶ形を 1 投稿にまとめない）
        if (keys == 0 && dir.Files.Count >= 2 && !dir.Files.Any(f => f.Category == FileCategory.Image))
            return null;
        var files = dir.Files.Order(Comparer<ScannedFile>.Create((a, b) => NaturalStringComparer.Instance.Compare(a.Name, b.Name))).ToList();
        var assets = files.Select((f, i) => ToAsset(f, FolderRole(f), i)).ToList();
        return new WorkCandidate(dir.RelativePath, WorkUnit.Folder, PostKind(files), dir.Name, PostFolderReason, false, assets);
    }

    /// <summary>
    /// 名前の型に合うファイルを、番号を除いた名前（束の名前）ごとに 1 作品にする。束の名前と同じ名前のファイル（説明の txt など）も束に入れる。
    /// 同じフォルダーに束の名前と同じ名前のフォルダー・ファイルがあれば束ねない（パスが重なるため）。束ねたファイルを返す。
    /// </summary>
    private static IEnumerable<ScannedFile> AddGroupWorks(ScannedDirectory dir, List<WorkCandidate> output, IReadOnlyList<Regex> templates,
        int minimum = 1)
    {
        var groups = new Dictionary<string, List<ScannedFile>>(StringComparer.OrdinalIgnoreCase);
        var unmatched = new List<ScannedFile>();
        foreach (var file in dir.Files)
        {
            if (FolderFormats.Match(templates, Path.GetFileNameWithoutExtension(file.Name)) is { } match)
            {
                if (!groups.TryGetValue(match.Key, out var list))
                    groups[match.Key] = list = [];
                list.Add(file);
            }
            else
            {
                unmatched.Add(file);
            }
        }
        foreach (var file in unmatched)
        {
            if (groups.TryGetValue(Path.GetFileNameWithoutExtension(file.Name), out var list))
                list.Add(file);
        }

        var taken = new HashSet<string>(dir.Directories.Select(d => d.Name).Concat(dir.Files.Select(f => f.Name)), StringComparer.OrdinalIgnoreCase);
        var grouped = new List<ScannedFile>();
        foreach (var (key, list) in groups)
        {
            if (taken.Contains(key) || list.Count < minimum)
                continue;
            list.Sort((a, b) => NaturalStringComparer.Instance.Compare(a.Name, b.Name));
            var assets = list.Select((f, i) => ToAsset(f, FolderRole(f), i)).ToList();
            output.Add(new WorkCandidate(Path.Combine(dir.RelativePath, key), WorkUnit.Group, PostKind(list), key,
                minimum > 1 ? GroupedNumberedReason : PostGroupReason, false, assets));
            grouped.AddRange(list);
        }
        return grouped;
    }

    /// <summary>
    /// 「集める」が保存した pixiv の何枚かの作品（「日付-題_p番号」）を、形式を付けていないフォルダーでも 1 作品にする。
    /// 種類は画像のまま（画像のメディアに残す）。ビューアでは投稿と同じくページの並びで読む。束ねたファイルを返す。
    /// </summary>
    private static List<ScannedFile> AddPixivWorks(ScannedDirectory dir, List<WorkCandidate> output, HashSet<ScannedFile> consumed)
    {
        var grouped = new List<ScannedFile>();
        var posts = dir.Files.Where(f => f.Category == FileCategory.Image && !consumed.Contains(f))
            .Select(f => (File: f, Saved: FolderFormats.PixivSaved(Path.GetFileNameWithoutExtension(f.Name))))
            .Where(x => x.Saved is not null)
            .GroupBy(x => x.Saved!.Value.Key, StringComparer.OrdinalIgnoreCase)
            .Where(g => g.Skip(1).Any())
            .ToList();
        if (posts.Count == 0)
            return grouped;
        var taken = new HashSet<string>(dir.Directories.Select(d => d.Name).Concat(dir.Files.Select(f => f.Name)), StringComparer.OrdinalIgnoreCase);
        foreach (var post in posts)
        {
            if (taken.Contains(post.Key))
                continue;
            var files = post.OrderBy(x => x.Saved!.Value.Page).ThenBy(x => x.File.Name, NaturalStringComparer.Instance).Select(x => x.File).ToList();
            output.Add(new WorkCandidate(Path.Combine(dir.RelativePath, post.Key), WorkUnit.Group, MediaKind.Image, post.Key, PixivPostReason, false,
                [.. files.Select((f, i) => ToAsset(f, AssetRole.Image, i))]));
            grouped.AddRange(files);
        }
        return grouped;
    }

    /// <summary>
    /// 投稿の種類: 画像が中心ならマンガ（v0.50.0。2026-10-30 ユーザー決定「束をマンガにするだけ」: 番号で束ねた画像はマンガとして読む。v0.49.0 までは画像）、
    /// 動画があれば動画、音声があれば音声、ほか（ZIP・PSD だけなど）は混在。
    /// </summary>
    private static MediaKind PostKind(IReadOnlyList<ScannedFile> files)
    {
        var images = files.Count(f => f.Category == FileCategory.Image);
        var video = files.Count(f => f.Category == FileCategory.Video);
        var audio = files.Count(f => f.Category == FileCategory.Audio);
        if (images > 0 && images >= video + audio)
            return MediaKind.Manga;
        if (video > 0)
            return MediaKind.Video;
        return audio > 0 ? MediaKind.Audio : MediaKind.Mixed;
    }

    private static WorkCandidate? TryFolderWork(ScannedDirectory dir, ScanFormats formats)
    {
        // 「作品名 [RJ…] v1.0\作品名\…」のような外側の包みフォルダーは中を見て判定し、作品は外側にする。
        // 名前が互いに含まれる場合だけ包みとみなす（「voice\作品」の voice を作品にしないため）
        var inner = dir;
        while (inner.Directories.Count == 1 && inner.Files.All(IsWrapperNoise) && IsWrapperOf(inner, inner.Directories[0]))
            inner = inner.Directories[0];

        MediaKind kind;
        string reason;
        if (inner.Files.Any(f => f.Category == FileCategory.Executable))
        {
            kind = MediaKind.Game;
            reason = "EXE を含むフォルダー";
        }
        else if (RjFolderKind(inner, dir.Name) is { } rj)
        {
            (kind, reason) = rj;
        }
        else if (BrowserWorkKind(inner, dir.Name) is { } browserKind)
        {
            kind = browserKind;
            reason = BrowserWorkReason;
        }
        else if (formats.HtmlGames && HasHtmlIndex(inner))
        {
            kind = MediaKind.Game;
            reason = HtmlGameReason;
        }
        else if (IsFlashFolder(inner))
        {
            kind = MediaKind.Game;
            reason = FlashFolderReason;
        }
        else if (AudioWorkReason(inner) is { } audioReason)
        {
            kind = MediaKind.Audio;
            reason = audioReason;
        }
        else
        {
            return null;
        }

        var files = new List<ScannedFile>();
        CollectFiles(dir, files);
        files.Sort((a, b) => NaturalStringComparer.Instance.Compare(a.RelativePath, b.RelativePath));
        // HTML5 ゲームは index.html を開くもの（主なファイル）にする
        var index = reason == HtmlGameReason ? inner.Files.First(f => IsHtmlIndex(f.Name)) : null;
        var assets = files.Select((f, i) => ToAsset(f, f == index ? AssetRole.Executable : FolderRole(f), i)).ToList();
        return new WorkCandidate(dir.RelativePath, WorkUnit.Folder, kind, dir.Name, reason, false, assets);
    }

    /// <summary>
    /// RJ で始まるフォルダー（[RJ…] を含む）は、中の構成（本編/おまけ・特典動画・深い階層）に関わらず 1 作品。
    /// 音声があれば音声、動画だけなら動画。EXE がどこかにあればゲームの可能性があるので、この規則では決めない。
    /// </summary>
    private static (MediaKind Kind, string Reason)? RjFolderKind(ScannedDirectory dir, string workName)
    {
        if (!RjPrefixPattern().IsMatch(workName) || CountRecursive(dir, FileCategory.Executable, int.MaxValue) > 0)
            return null;
        if (CountRecursive(dir, FileCategory.Audio, int.MaxValue) > 0)
            return (MediaKind.Audio, "RJ で始まるフォルダー（音声を含む）");
        if (CountRecursive(dir, FileCategory.Video, int.MaxValue) > 0)
            return (MediaKind.Video, "RJ で始まるフォルダー（動画のみ）");
        return null;
    }

    public const string AudioZipReason = "音声の ZIP（展開せずに再生）";

    public const string FlashFolderReason = "Flash（SWF）のフォルダー";

    public const string HtmlGameReason = "HTML5 ゲーム（index.html のフォルダー）";

    public const string ExternalFileReason = "既定のアプリで開く形式";

    /// <summary>
    /// index.html（.htm）が直下にあるフォルダーは HTML5 ゲーム 1 作品（v0.56.0。D11。メディアの拡張子に html を入れたときだけ）。
    /// 走査では HTML を開かない（中身を読まない）。開くときはユーザーの操作で既定のブラウザに渡す。
    /// </summary>
    private static bool HasHtmlIndex(ScannedDirectory dir) => dir.Files.Any(f => IsHtmlIndex(f.Name));

    private static bool IsHtmlIndex(string fileName) =>
        IsBrowserPage(fileName) && Path.GetFileNameWithoutExtension(fileName).Equals("index", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// SWF が直下に 1 つだけで、下のフォルダーにほかの SWF・EXE・動画・音声・ZIP・PDF がない（設定や画像だけの）フォルダーは、Flash のゲーム 1 作品。
    /// SWF が複数ある・ほかの作品が入っているフォルダーはまとめず、SWF を 1 つずつ作品にする。
    /// </summary>
    private static bool IsFlashFolder(ScannedDirectory dir) =>
        dir.Files.Count(f => f.Category == FileCategory.Flash) == 1
        && CountRecursive(dir, FileCategory.Flash, int.MaxValue) == 1
        && !dir.Files.Any(f => f.Category is FileCategory.Video or FileCategory.Audio or FileCategory.Archive or FileCategory.Pdf)
        && !dir.Directories.Any(d => new[] { FileCategory.Executable, FileCategory.Video, FileCategory.Audio, FileCategory.Archive, FileCategory.Pdf }
            .Any(c => CountRecursive(d, c, int.MaxValue) > 0));

    public const string BrowserWorkReason = "ブラウザで開く形式の作品（HTML と動画・音声のフォルダー）";

    /// <summary>
    /// 「作品名\作品名.html ＋ data\video・data\voice」のように、ブラウザで開く HTML と、その下のフォルダーの動画・音声でできた作品は、
    /// フォルダー全体で 1 作品（2026-10-29 ユーザー決定。中の断片を 1 つずつ作品にしない）。動画があれば動画、音声だけなら音声。
    /// HTML は作品名か index の名前のものだけを見る（説明用の HTML が 1 つあるだけのフォルダーをまとめないため）。走査では HTML を開かない。
    /// </summary>
    private static MediaKind? BrowserWorkKind(ScannedDirectory dir, string workName)
    {
        var hasPage = dir.Files.Any(f => IsBrowserPage(f.Name)
            && Path.GetFileNameWithoutExtension(f.Name) is var stem
            && (stem.Equals(workName, StringComparison.OrdinalIgnoreCase) || stem.Equals(dir.Name, StringComparison.OrdinalIgnoreCase)
                || stem.Equals("index", StringComparison.OrdinalIgnoreCase)));
        if (!hasPage || !dir.Directories.Any(d => CountRecursive(d, FileCategory.Video, int.MaxValue) + CountRecursive(d, FileCategory.Audio, int.MaxValue) > 0))
            return null;
        return CountRecursive(dir, FileCategory.Video, int.MaxValue) > 0 ? MediaKind.Video : MediaKind.Audio;
    }

    public static bool IsBrowserPage(string fileName) =>
        Path.GetExtension(fileName) is var extension
        && (extension.Equals(".html", StringComparison.OrdinalIgnoreCase) || extension.Equals(".htm", StringComparison.OrdinalIgnoreCase));

    private static string? AudioWorkReason(ScannedDirectory dir)
    {
        var audio = CountRecursive(dir, FileCategory.Audio, depth: 2);
        if (audio < 2 || CountRecursive(dir, FileCategory.Video, depth: 2) > 0)
            return null;

        var direct = dir.Files.Where(f => f.Category == FileCategory.Audio).ToList();
        if (direct.Count >= 2 && direct.Count(f => TrackPattern().IsMatch(Path.GetFileNameWithoutExtension(f.Name))) * 2 >= direct.Count
            || HaveRunningNumbers(direct.Select(f => Path.GetFileNameWithoutExtension(f.Name))))
            return "トラック番号付きの音声フォルダー";

        if (dir.Directories.Any(d => FormatFolderPattern().IsMatch(d.Name) && d.Files.Any(f => f.Category == FileCategory.Audio)))
            return "形式別フォルダー（mp3/wav 等）を持つ音声フォルダー";

        return null;
    }

    /// <summary>
    /// 3 曲以上の全部が「1引っ越し」「2初出勤」「3帰宅」のように番号で始まり、番号が 1 から（0 からも）順にそろっているか
    /// （番号のあとに区切りのない曲。2027-01-02 ユーザー指摘「ただしくよみこめてない」）。
    /// </summary>
    public static bool HaveRunningNumbers(IEnumerable<string> names)
    {
        var numbers = new List<int>();
        foreach (var name in names)
        {
            if (LeadingNumberPattern().Match(name.Normalize(NormalizationForm.FormKC)) is not { Success: true } match)
                return false;
            numbers.Add(int.Parse(match.Groups[1].ValueSpan, System.Globalization.CultureInfo.InvariantCulture));
        }
        numbers.Sort();
        return numbers.Count >= 3 && numbers[0] is 0 or 1 && numbers[^1] - numbers[0] == numbers.Count - 1 && numbers.Distinct().Count() == numbers.Count;
    }

    public const string AuthorAudioWorkReason = "作者のフォルダーの中の音声作品（フォルダー 1 つ）";

    public const string ShopAudioWorkReason = "Dlsite・Booth のフォルダーの中の音声作品（フォルダー 1 つ）";

    /// <summary>
    /// 作者のフォルダー（作者^名前）のすぐ下の、音声を含み下にフォルダーを持つフォルダーは、中の構成に関わらず 1 作品
    /// （2026-11-12 ユーザー指摘「音声のメディア別が崩れすぎてる。作者フォルダの中に複数作品があると崩れる？」）。
    /// 「作品\01_本編（WAV）\01_BGM・SEあり\T01….wav」「作品\MP3\SE有り\【1】.mp3」「作品\購入特典\シナリオ\….pdf」のように深い作品が、
    /// 曲・PDF・画像の 1 つずつに分かれて並んでいた。EXE を含む・動画のほうが多いフォルダーはこの規則では決めない（ゲーム・動画の作品）。
    /// 下にフォルダーのないフォルダー（投稿が並ぶだけのフォルダー）は今の判定のまま。
    /// 買った作品を入れる Dlsite・Booth のフォルダー（「Dlsite\[サークル名] 作品名」。ADR 0011・0027）のすぐ下のフォルダーも同じ。
    /// </summary>
    private static WorkCandidate? TryAuthorAudioWork(ScannedDirectory dir)
    {
        if (dir.Directories.Count == 0
            || Path.GetFileName(Path.GetDirectoryName(dir.RelativePath.Replace('/', '\\').TrimEnd('\\'))) is not { } parent
            || (AuthorFolders.NameOf(parent) is null && !AuthorFolders.IsShopFolder(parent)))
            return null;
        var audio = CountRecursive(dir, FileCategory.Audio, int.MaxValue);
        if (audio == 0 || CountRecursive(dir, FileCategory.Executable, int.MaxValue) > 0
            || CountRecursive(dir, FileCategory.Video, int.MaxValue) > audio)
            return null;
        var files = new List<ScannedFile>();
        CollectFiles(dir, files);
        files.Sort((a, b) => NaturalStringComparer.Instance.Compare(a.RelativePath, b.RelativePath));
        var assets = files.Select((f, i) => ToAsset(f, FolderRole(f), i)).ToList();
        return new WorkCandidate(dir.RelativePath, WorkUnit.Folder, MediaKind.Audio, dir.Name,
            AuthorFolders.IsShopFolder(parent) ? ShopAudioWorkReason : AuthorAudioWorkReason, false, assets);
    }

    public const string VersionedAudioWorkReason = "版のフォルダー（SEあり・なし、mp3・wav など）を持つ音声作品";

    /// <summary>
    /// 「作品\01_SEあり\…」「作品\03_SEなし\…」のように、同じ曲の版のフォルダーが 2 つ以上並ぶフォルダーは、全体で 1 作品（音声）。
    /// 版のフォルダーは「01_」で始まると分類用のフォルダーと同じ名前になり、中の曲・絵が 1 つずつの作品に分かれていた（2026-12-25 ユーザー指摘）。
    /// 別々の作品が並ぶ棚をまとめないよう、フォルダーの名前が版を表すことと、曲がそろっていることの両方を見る。
    /// </summary>
    private static WorkCandidate? TryVersionedAudioWork(ScannedDirectory dir)
    {
        var versions = dir.Directories.Where(d => IsVersionFolder(d.Name))
            .Select(d => d.Files.Where(f => f.Category == FileCategory.Audio)
                .Select(f => Path.GetFileNameWithoutExtension(f.Name).Normalize(NormalizationForm.FormKC)).ToHashSet(StringComparer.OrdinalIgnoreCase))
            .Where(tracks => tracks.Count >= 2).ToList();
        if (!versions.Where((a, i) => versions.Skip(i + 1).Any(b => HaveSameTracks(a, b))).Any())
            return null;
        if (CountRecursive(dir, FileCategory.Executable, int.MaxValue) > 0
            || CountRecursive(dir, FileCategory.Video, int.MaxValue) > CountRecursive(dir, FileCategory.Audio, int.MaxValue))
            return null;
        var files = new List<ScannedFile>();
        CollectFiles(dir, files);
        files.Sort((a, b) => NaturalStringComparer.Instance.Compare(a.RelativePath, b.RelativePath));
        var assets = files.Select((f, i) => ToAsset(f, FolderRole(f), i)).ToList();
        return new WorkCandidate(dir.RelativePath, WorkUnit.Folder, MediaKind.Audio, dir.Name, VersionedAudioWorkReason, false, assets);
    }

    /// <summary>版を表す名前のフォルダーか（「01_SEあり(推奨)」「03_SEなし」「WAV」）。</summary>
    public static bool IsVersionFolder(string name) => VersionFolderPattern().IsMatch(name.Normalize(NormalizationForm.FormKC));

    /// <summary>半分以上の曲が同じ名前か、曲の番号が全部そろっている（「1 おわり SEあり」と「1 おわり(SEなし)」）。</summary>
    private static bool HaveSameTracks(HashSet<string> a, HashSet<string> b)
    {
        if (a.Count(b.Contains) * 2 >= Math.Min(a.Count, b.Count))
            return true;
        var (left, right) = (Numbers(a), Numbers(b));
        return left.Count == a.Count && right.Count == b.Count && left.SetEquals(right);

        static HashSet<int> Numbers(HashSet<string> tracks) =>
            [.. tracks.Select(t => TrackNumberPattern().Match(t)).Where(m => m.Success).Select(m => int.Parse(m.Groups[1].ValueSpan, CultureInfo.InvariantCulture))];
    }

    public const string PartsAudioWorkReason = "本編・台本・特典などのフォルダーに分かれた音声作品";

    /// <summary>
    /// 「作品\本編\…」「作品\台本\…」「作品\画像\…」のように、作品の中の分け方の名前のフォルダーを持つ音声は、外側のフォルダーで 1 作品
    /// （2027-01-02 ユーザー指摘「ダブルタップしてもビュワーに行かず中の階層に行く」。「本編」だけが作品になり、外側は棚として出ていた）。
    /// 番号だけのフォルダー（「作品\RJ01234567-site」）を 1 つ持つだけのフォルダーも、外側を作品にする。
    /// 別々の作品が並ぶ棚をまとめないよう、音声の入っているフォルダーがどれも分け方の名前か、その曲の別版であることを見る。
    /// </summary>
    private static WorkCandidate? TryPartsAudioWork(ScannedDirectory dir)
    {
        if (dir.Directories.Count == 0 || IsShelfName(dir.Name) || dir.Files.Any(f => f.Category == FileCategory.Archive))
            return null;
        var (audio, video) = (CountRecursive(dir, FileCategory.Audio, int.MaxValue), CountRecursive(dir, FileCategory.Video, int.MaxValue));
        if (audio == 0 || video > audio || CountRecursive(dir, FileCategory.Executable, int.MaxValue) > 0)
            return null;
        var direct = dir.Files.Count(f => f.Category == FileCategory.Audio);
        var isWrapper = direct == 0 && dir.Directories.Count == 1 && IsTitledWrapper(dir.Name, dir.Directories[0].Name);
        // 曲がじかに何曲も並ぶフォルダーは、作者の投稿などを集めた棚かもしれない（番号の付いた曲なら、先にほかの規則で 1 作品になる）
        if (!isWrapper && (direct > MostLooseTracks || !dir.Directories.Any(HasPartName) || !HasOnlyParts(dir)))
            return null;
        var files = new List<ScannedFile>();
        CollectFiles(dir, files);
        files.Sort((a, b) => NaturalStringComparer.Instance.Compare(a.RelativePath, b.RelativePath));
        var assets = files.Select((f, i) => ToAsset(f, FolderRole(f), i)).ToList();
        return new WorkCandidate(dir.RelativePath, WorkUnit.Folder, MediaKind.Audio, dir.Name, PartsAudioWorkReason, false, assets);
    }

    /// <summary>これより短い名前の外側のフォルダーは、作品の題名ではなく棚の名前とみなす（「voice\RJ01234567」）。</summary>
    private const int ShortestWrapperTitle = 10;

    private const int MostLooseTracks = 3;

    /// <summary>音声の入っている下のフォルダーが、どれも作品の中の分け方の名前か、その曲の別版か。</summary>
    private static bool HasOnlyParts(ScannedDirectory dir)
    {
        var (parts, others) = (new List<HashSet<string>>(), new List<HashSet<string>>());
        Gather(dir, true);
        return others.TrueForAll(o => o.Count >= 3 && parts.Exists(p => HaveSameTracks(o, p)));

        void Gather(ScannedDirectory at, bool inParts)
        {
            foreach (var sub in at.Directories)
            {
                var isPart = inParts && (IsPartFolder(sub.Name) || PlainPartPattern().IsMatch(PartNameOf(sub.Name)));
                var tracks = sub.Files.Where(f => f.Category == FileCategory.Audio).Select(f => Path.GetFileNameWithoutExtension(f.Name).Normalize(NormalizationForm.FormKC)).ToHashSet(StringComparer.OrdinalIgnoreCase);
                if (tracks.Count > 0)
                    (isPart ? parts : others).Add(tracks);
                Gather(sub, isPart);
            }
        }
    }

    /// <summary>「本編」「台本」などのフォルダーがあるか（版のフォルダーの中も）。版の名前だけなら、違う曲の並ぶ棚かもしれないので、<see cref="TryVersionedAudioWork"/> に任せる。</summary>
    private static bool HasPartName(ScannedDirectory dir) =>
        PartPattern().IsMatch(PartNameOf(dir.Name)) || IsPartFolder(dir.Name) && dir.Directories.Any(HasPartName);

    /// <summary>作品の中を分けるフォルダーの名前か（「01本編」「台本類」「03おまけ_動画部分音声」「2_SEなし」「左右逆」）。</summary>
    public static bool IsPartFolder(string name)
    {
        var bare = PartNameOf(name);
        return PartPattern().IsMatch(bare) || VersionFolderPattern().Match(bare) is { Success: true, Index: 0 } && VersionFolderPattern().Replace(bare, "").Count(char.IsLetter) <= 6;
    }

    /// <summary>分類用・作者・店のフォルダーの名前か（作品の題名ではない）。</summary>
    public static bool IsShelfName(string name) => CategoryFolderPattern().IsMatch(name) || AuthorFolders.NameOf(name) is not null || AuthorFolders.IsShopFolder(name);

    /// <summary>題名のフォルダーの中に、番号だけのフォルダーがある形か。</summary>
    public static bool IsTitledWrapper(string outer, string inner) => outer.Length >= ShortestWrapperTitle && IsNumberOnly(inner);

    /// <summary>作品番号と、付いていても英数字だけのフォルダーの名前か（題名がない）。</summary>
    public static bool IsNumberOnly(string name) => NumberOnlyPattern().IsMatch(name.Normalize(NormalizationForm.FormKC));

    /// <summary>頭の番号と記号を外した名前。</summary>
    private static string PartNameOf(string name) => PartLeadPattern().Replace(name.Normalize(NormalizationForm.FormKC), "");

    public const string MusicTrackReason = "音楽フォルダーの曲";

    private static void AddFileWorks(ScannedDirectory dir, List<WorkCandidate> output, bool music, IReadOnlyList<Regex>? templates,
        ScanFormats formats, HashSet<ScannedFile>? consumed = null, bool sidecars = true)
    {
        consumed ??= [];
        if (templates is not null)
            consumed.UnionWith(AddGroupWorks(dir, output, templates));
        else if (!music)
            consumed.UnionWith(AddPixivWorks(dir, output, consumed));
        foreach (var primary in dir.Files.Where(f => !consumed.Contains(f)).Where(f => f.Category is FileCategory.Video or FileCategory.Audio or FileCategory.Archive or FileCategory.Pdf or FileCategory.Flash
            || (f.Category == FileCategory.Other && formats.KindOf(f.Name) is not null)))
        {
            var stem = Path.GetFileNameWithoutExtension(primary.Name);
            // psd・clip（開き方が画像）と同じ名前の画像は書き出した絵なので、付属にせず 1 枚の項目のままにする（v0.56.0）
            var imageFormat = primary.Category == FileCategory.Other && formats.KindOf(primary.Name) == MediaKind.Image;
            var siblings = !sidecars ? new List<ScannedFile>() : dir.Files
                .Where(f => f != primary && !consumed.Contains(f) && IsSidecarOf(f.Name, stem)
                    && (f.Category is FileCategory.Subtitle or FileCategory.Metadata || (f.Category == FileCategory.Image && !imageFormat)))
                .ToList();
            consumed.UnionWith(siblings);

            // 既定のアプリで開く形式（v0.56.0。D14）: 種類はその拡張子を入れたメディアの開き方
            var (kind, role, reason, needsReview) = primary.Category == FileCategory.Other && formats.KindOf(primary.Name) is { } external
                ? (external, AssetRole.Attachment, $"{ExternalFileReason}（.{MediaExtensions.OfPath(primary.Name)}）", false)
                : ClassifyPrimary(primary);
            if (music && primary.Category == FileCategory.Audio)
                reason = MusicTrackReason;
            var assets = new List<CandidateAsset> { ToAsset(primary, role, 0) };
            assets.AddRange(siblings.Select((f, i) => ToAsset(f, f.Category switch
            {
                FileCategory.Subtitle => AssetRole.Subtitle,
                FileCategory.Metadata => AssetRole.Metadata,
                _ => AssetRole.Cover,
            }, i + 1)));
            output.Add(new WorkCandidate(primary.RelativePath, WorkUnit.File, kind, ZipTitle(primary, kind) ?? stem, reason, needsReview, assets));
        }

        // 付属ファイルにならなかった画像は 1 枚 = 1 項目（写真）。音楽フォルダーのジャケット画像（cover / folder 等）は項目にしない
        foreach (var image in dir.Files.Where(f => f.Category == FileCategory.Image && !consumed.Contains(f)
            && !(music && CoverPattern().IsMatch(Path.GetFileNameWithoutExtension(f.Name)))))
        {
            output.Add(new WorkCandidate(image.RelativePath, WorkUnit.File, MediaKind.Image,
                Path.GetFileNameWithoutExtension(image.Name), "画像ファイル（1枚単位）", false, [ToAsset(image, AssetRole.Image, 0)]));
        }
    }

    private static (MediaKind Kind, AssetRole Role, string Reason, bool NeedsReview) ClassifyPrimary(ScannedFile file)
    {
        switch (file.Category)
        {
            case FileCategory.Video:
                return (MediaKind.Video, AssetRole.Video, "動画ファイル", false);
            case FileCategory.Audio:
                return (MediaKind.Audio, AssetRole.AudioTrack, "音声ファイル（単体）", false);
            case FileCategory.Pdf:
                return (MediaKind.Manga, AssetRole.BookPdf, "PDF", false);
            case FileCategory.Flash:
                return (MediaKind.Game, AssetRole.Executable, "Flash（SWF）", false);
        }

        // RAR・7z も ZIP と同じに分ける（2026-11-28。ADR 0009）。理由の文の「ZIP」をその形式の名前にする（ZIP の文は前のまま）
        var label = ArchiveFormats.Label(file.Name);
        return file.Zip switch
        {
            null => (MediaKind.Mixed, AssetRole.Attachment, $"{label} を読めなかった", true),
            { Executables: > 0 } => (MediaKind.Game, AssetRole.Attachment, $"EXE を含む {label}（未展開）", false),
            // 音声作品の ZIP（DLsite の RJ….zip など）。台本の画像・テキストが付いていても、画像より音声が多ければ音声。
            // RAR・7z の中の音声はアプリでは再生しない（既定のアプリで開く）
            { Audio: > 0 } z when z.Audio >= z.Images => (MediaKind.Audio, AssetRole.AudioTrack,
                ArchiveFormats.IsZip(file.Name) ? AudioZipReason : $"音声の {label}（既定のアプリで開く）", false),
            // 巻ごとの書庫をまとめた書庫（画像がなく、名前の自然順で最初の中の書庫が画像中心。ビューアは中の書庫をつないで読む。ADR 0010）
            { Inner: { Executables: 0, Images: > 0 } inner } when inner.Images * 2 >= inner.Total && inner.Audio < inner.Images
                => (MediaKind.Manga, AssetRole.BookArchive, $"画像中心の書庫をまとめた {label}", false),
            { Images: > 0 } z when z.Images * 2 >= z.Total => (MediaKind.Manga, AssetRole.BookArchive, $"画像中心の {label}", false),
            _ => (MediaKind.Mixed, AssetRole.Attachment, $"中身が画像中心でない {label}", true),
        };
    }

    private static AssetRole FolderRole(ScannedFile file) => file.Category switch
    {
        FileCategory.Audio => AssetRole.AudioTrack,
        FileCategory.Video => AssetRole.Video,
        FileCategory.Image when CoverPattern().IsMatch(Path.GetFileNameWithoutExtension(file.Name)) => AssetRole.Cover,
        FileCategory.Image => AssetRole.Image,
        FileCategory.Executable or FileCategory.Flash => AssetRole.Executable,
        FileCategory.Subtitle => AssetRole.Subtitle,
        FileCategory.Metadata => AssetRole.Metadata,
        _ => AssetRole.Attachment,
    };

    /// <summary>包みフォルダーの判定で無視してよいファイル（説明書・リンク等）。</summary>
    private static bool IsWrapperNoise(ScannedFile file) =>
        file.Category is FileCategory.Other or FileCategory.Metadata or FileCategory.Script;

    private static bool IsWrapperOf(ScannedDirectory outer, ScannedDirectory inner) =>
        outer.Name.Contains(inner.Name, StringComparison.OrdinalIgnoreCase)
        || inner.Name.Contains(outer.Name, StringComparison.OrdinalIgnoreCase);

    private static bool IsSidecarOf(string fileName, string primaryStem)
    {
        var stem = Path.GetFileNameWithoutExtension(fileName);
        return stem.Equals(primaryStem, StringComparison.OrdinalIgnoreCase)
            || stem.StartsWith(primaryStem + ".", StringComparison.OrdinalIgnoreCase);
    }

    private static int CountRecursive(ScannedDirectory dir, FileCategory category, int depth) =>
        dir.Files.Count(f => f.Category == category)
        + (depth > 0 ? dir.Directories.Sum(d => CountRecursive(d, category, depth - 1)) : 0);

    private static void CollectFiles(ScannedDirectory dir, List<ScannedFile> files)
    {
        files.AddRange(dir.Files);
        foreach (var sub in dir.Directories)
            CollectFiles(sub, files);
    }

    private static CandidateAsset ToAsset(ScannedFile file, AssetRole role, int ordinal) =>
        new(file.RelativePath, file.SizeBytes, file.ModifiedUtc, role, ordinal);

    // P1 番号_名前 / P2 @名前
    [GeneratedRegex(@"^(?:\d{1,3}_|@)")]
    private static partial Regex CategoryFolderPattern();

    // 「RJ01234567 …」「[RJ01234567] …」（§2.4 の音声テンプレート）など、名前が RJ 番号で始まる
    [GeneratedRegex(@"^[\[(（【]?\s*RJ\d{6,8}(?!\d)", RegexOptions.IgnoreCase)]
    private static partial Regex RjPrefixPattern();

    // 「RJ01234567」「[RJ01234567]」「RJ01234567 (1)」など、番号だけの名前
    [GeneratedRegex(@"^[\[(（【]?\s*[RBV]J\d{6,8}\s*[\])）】]?(?:\s*\(\d+\))?$", RegexOptions.IgnoreCase)]
    private static partial Regex BareIdPattern();

    // 01 / 01_ / 1. / tr01 / track 1 / トラック1（日付の 8 桁は含めない）
    [GeneratedRegex(@"^(?:\d{1,3}|tr(?:ack)?\s*\d{1,3}|トラック\s*\d{1,3})(?:[\s._\-)\]]|$)", RegexOptions.IgnoreCase)]
    private static partial Regex TrackPattern();

    [GeneratedRegex(@"^([0-9]{1,3})(?![0-9])")]
    private static partial Regex LeadingNumberPattern();

    [GeneratedRegex(@"^[\W_\d]+")]
    private static partial Regex PartLeadPattern();

    // 作品の題名には使わない、中の分け方の名前。集めたものの名前（特典まとめ）は除く
    [GeneratedRegex(@"^(?:本編|本篇|全編|台本|脚本|シナリオ|スクリプト|セリフ|台詞|おまけ|オマケ|特典|ボーナス|ジャケット|完全版|左右\s*(?:逆|反転|入)|script|scenario|bonus|omake)(?!.*(?:まとめ|一覧|コレクション))", RegexOptions.IgnoreCase)]
    private static partial Regex PartPattern();

    // 棚の名前にもなるので、これだけでは作品とみなさない
    [GeneratedRegex(@"^(?:音声|ボイス|音源|トラック|tracks?|voices?|audio|sounds?|高音質|通常|ノーマル|体験版|サンプル|予告|動画|フリートーク|dis[ck]\s*\d*|cd\s*\d*)(?:データ|ファイル|版|類|等)?$", RegexOptions.IgnoreCase)]
    private static partial Regex PlainPartPattern();

    [GeneratedRegex(@"^[\[(【]?\s*(?:RJ|VJ|BJ)\d{6,8}\s*[\])】]?(?:[-_ .]+[A-Za-z0-9.\-_]*)?$", RegexOptions.IgnoreCase)]
    private static partial Regex NumberOnlyPattern();

    [GeneratedRegex(@"^(?:mp3|wav|flac|ogg|m4a|aac|opus|wma)", RegexOptions.IgnoreCase)]
    private static partial Regex FormatFolderPattern();

    /// <summary>版を表すフォルダーの名前（SEあり・効果音なし・BGM 有り・mp3・WAV版 など）。</summary>
    [GeneratedRegex(@"(?:SE|効果音|BGM|環境音|ノイズ|射精音)\s*\(?\s*(?:あり|アリ|なし|ナシ|有|無|抜|入)|(?<![A-Za-z])(?:mp3|wav|flac|ogg|m4a|aac|opus)(?![A-Za-z])", RegexOptions.IgnoreCase)]
    private static partial Regex VersionFolderPattern();

    /// <summary>曲の名前の始めの番号（「01 はじまり」「トラック1」）。</summary>
    [GeneratedRegex(@"^\D{0,6}?([0-9]{1,3})(?![0-9])")]
    private static partial Regex TrackNumberPattern();

    [GeneratedRegex(@"^(?:cover|jacket|folder|表紙|ジャケット)", RegexOptions.IgnoreCase)]
    private static partial Regex CoverPattern();
}
/// <summary>フォルダーに効くまとめ方と、それを付けたフォルダー（ルートからの相対パス。深さはここから数える。v0.55.0）。</summary>
public sealed record GroupingAt(FolderGrouping Grouping, string From);
