using System.Collections.ObjectModel;
using System.IO;
using System.Text;
using System.Windows.Media.Imaging;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using MediaShelf.App.Services;
using MediaShelf.Core.Catalog;
using MediaShelf.Core.Model;

namespace MediaShelf.App.ViewModels;

/// <summary>作品の中身の画面の 1 行（フォルダー・ファイル・画像のサムネイルの並び）。</summary>
public sealed partial class ContentNode : ObservableObject
{
    public ContentNode(string name, ContentNode? parent, ContentEntry? entry = null)
    {
        Name = name;
        Parent = parent;
        Entry = entry;
    }

    /// <summary>フォルダーの中の画像をまとめた、サムネイルの並びの行（2026-10-29 ユーザー希望: 画像はサムネイルで表示）。</summary>
    public ContentNode(ContentNode? parent, IReadOnlyList<ContentNode> images)
        : this($"画像 {images.Count} 枚", parent)
    {
        Images = images;
    }

    /// <summary>サムネイルの並びの行なら、その画像。</summary>
    public IReadOnlyList<ContentNode> Images { get; } = [];

    public bool IsGallery => Images.Count > 0;

    /// <summary>区切りの見出し（「本編」「字幕」など。選べない）。</summary>
    public bool IsHeading { get; private init; }

    public static ContentNode Heading(string name) => new(name, null) { IsHeading = true };

    /// <summary>木ではなく、並びの中に出している（字下げしない。曲は番号・曲名・長さの行にする）。</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IndentWidth), nameof(IsTrackRow))]
    public partial bool IsFlat { get; set; }

    public bool IsTrackRow => IsFlat && IsPlayable;

    public string TrackNumber { get; internal set; } = "";

    /// <summary>番号と拡張子を除いた曲名。</summary>
    public string TrackTitle { get; internal set; } = "";

    public const string UnknownLength = "…";

    /// <summary>曲の長さ（「12:34」）。読むまでは「…」、読めなければ空。</summary>
    [ObservableProperty]
    public partial string Length { get; set; } = UnknownLength;

    /// <summary>画像の小さな絵（サムネイルの並びが画面に出たときに読む）。</summary>
    [ObservableProperty]
    public partial BitmapSource? Thumbnail { get; set; }

    internal bool ThumbnailsRequested { get; set; }

    public string Name { get; }

    public ContentNode? Parent { get; }

    /// <summary>何段下か（いちばん上は 0）。</summary>
    public int Depth => Parent is { } parent ? parent.Depth + 1 : 0;

    /// <summary>行の左の空き。</summary>
    public System.Windows.GridLength IndentWidth => new(IsFlat ? 0 : Depth * 16);

    /// <summary>行に「再生」を出す。</summary>
    public bool CanPlayRow => IsPlayable || CanPlayFolder;

    /// <summary>ファイルなら中身。フォルダーなら null。</summary>
    public ContentEntry? Entry { get; }

    public ObservableCollection<ContentNode> Children { get; } = [];

    public bool IsFolder => Entry is null && !IsGallery && !IsHeading;

    public bool IsAudio => Entry?.Category == FileCategory.Audio;

    public bool IsPlayable => Entry?.Category is FileCategory.Audio or FileCategory.Video;

    public bool IsImage => Entry?.Category == FileCategory.Image;

    public bool IsPdf => Entry?.Category == FileCategory.Pdf;

    /// <summary>曲の入ったフォルダー（「このフォルダーを再生」を出す）。</summary>
    public bool CanPlayFolder => IsFolder && Descendants().Any(n => n.IsAudio);

    public bool IsText => Entry is { } entry && WorkContentsViewModel.IsTextFile(entry.RelativePath);

    /// <summary>Segoe Fluent Icons の文字。</summary>
    public string Glyph => Entry?.Category switch
    {
        null => "",
        FileCategory.Audio => "",
        FileCategory.Video => "",
        FileCategory.Image => "",
        FileCategory.Pdf => "",
        _ when IsText => "",
        _ => "",
    };

    /// <summary>フォルダーは「12 曲」など中の数、ファイルは大きさ。</summary>
    public string Detail => Entry is { } entry ? WorkRow.FormatSize(entry.SizeBytes) : IsGallery ? "" : FolderDetail();

    [ObservableProperty]
    public partial bool IsExpanded { get; set; }

    internal event Action<ContentNode>? ExpandedChanged;

    partial void OnIsExpandedChanged(bool value) => ExpandedChanged?.Invoke(this);

    [ObservableProperty]
    public partial bool IsSelected { get; set; }

    /// <summary>今再生している曲。</summary>
    [ObservableProperty]
    public partial bool IsCurrent { get; set; }

    /// <summary>同じ曲の別版の一番上のフォルダー（SEあり / SEなし など。v0.28.0）。</summary>
    public bool IsVariant { get; set; }

    /// <summary>「続きから再生」「最初から再生」で流す版。</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanMakeDefaultVariant))]
    public partial bool IsDefaultVariant { get; set; }

    public bool CanMakeDefaultVariant => IsVariant && !IsDefaultVariant;

    public IEnumerable<ContentNode> Descendants() => IsGallery ? Images : Children.SelectMany(c => c.Descendants().Prepend(c));

    private string FolderDetail()
    {
        var files = Descendants().Where(n => n.Entry is not null).ToList();
        var audio = files.Count(n => n.IsAudio);
        return audio > 0 ? $"{audio} 曲" : $"{files.Count} 個";
    }
}

/// <summary>
/// 作品の中身の画面（DLsite のように、作品の中のフォルダーとファイルを木で見せる）。音声の作品で使う。
/// 曲を選ぶと、その曲が入っているフォルダーの曲だけを順に再生する（SEあり / SEなし などを混ぜない）。
/// 画像・テキスト・PDF は右の見る場所に出す（ZIP の中も展開せずに読む）。
/// </summary>
public sealed partial class WorkContentsViewModel : ObservableObject
{
    private const long MaxImageBytes = 64L * 1024 * 1024;
    private const long MaxTextBytes = 2L * 1024 * 1024;
    // .lrc（歌詞）・字幕もテキストとして見せる（2026-11-13）
    private static readonly string[] TextExtensions =
    [
        ".txt", ".md", ".markdown", ".log", ".csv", ".tsv", ".ini", ".cfg", ".conf", ".nfo", ".lrc", ".srt", ".vtt", ".ass", ".ssa", ".cue",
        ".json", ".xml", ".yaml", ".yml", ".toml", ".css", ".js", ".py", ".ps1", ".bat", ".cmd",
    ];

    private readonly Func<ContentEntry, long, byte[]?> _read;

    /// <summary>画面に出ている（ほかの作品に替えた・閉じたら false）。</summary>
    internal bool IsShown { get; set; } = true;

    public WorkContentsViewModel(WorkRow work, IReadOnlyList<ContentEntry> entries, Func<ContentEntry, long, byte[]?>? read = null)
    {
        Work = work;
        Entries = entries;
        _read = read ?? LibraryService.ReadContent;
        Roots = Build(entries);
        // 最初は曲の入ったフォルダーまで開いておく
        foreach (var node in Roots.SelectMany(r => r.Descendants().Prepend(r)).Where(n => n.IsAudio))
            ExpandTo(node);
        // 同じ曲の別版のフォルダー（作品の既定の曲の一覧と同じ見分け方）
        var audio = PlaylistOrder.PreferMp3(entries.Where(e => e.Category == FileCategory.Audio).Select(e => e.RelativePath))
            .Order(NaturalStringComparer.Instance).ToList();
        Variants = PlaylistOrder.VariantFolders(audio);
        foreach (var root in Roots.Where(r => r.IsFolder))
            root.IsVariant = Variants.Contains(root.Name, StringComparer.OrdinalIgnoreCase);
        MarkDefaultVariant();
        SortOut();
        FillRows();
        foreach (var folder in AllNodes.Where(n => n.IsFolder))
            folder.ExpandedChanged += OnExpandedChanged;
        First = new(this) { IsActive = true };
    }

    /// <summary>別版の一番上のフォルダー（なければ空）。</summary>
    public IReadOnlyList<string> Variants { get; }

    /// <summary>作品ごとに選んだ既定の版（v0.28.0。null なら最初のフォルダー）。</summary>
    public string? PreferredVariant
    {
        get;
        init
        {
            field = value;
            MarkDefaultVariant();
            if (VersionOf(DefaultTracks().FirstOrDefault()) is { } version)
                Choose(version);
        }
    }

    /// <summary>既定の版を変えた（フォルダー名）。</summary>
    public event Action<string>? DefaultVariantRequested;

    private void MarkDefaultVariant()
    {
        var chosen = Variants.FirstOrDefault(v => v.Equals(PreferredVariant, StringComparison.OrdinalIgnoreCase)) ?? Variants.FirstOrDefault();
        foreach (var root in Roots.Where(r => r.IsVariant))
            root.IsDefaultVariant = root.Name.Equals(chosen, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>「既定の版にする」: このフォルダーを「続きから再生」「最初から再生」で流す版にする。</summary>
    [RelayCommand]
    private void SetDefaultVariant(ContentNode? folder)
    {
        if (folder is not { IsVariant: true } || folder.IsDefaultVariant)
            return;
        foreach (var root in Roots.Where(r => r.IsVariant))
            root.IsDefaultVariant = ReferenceEquals(root, folder);
        // 「フォルダー」の右クリックから変えたときは、「曲」の版も合わせる
        if (Version is { } version && !version.Tracks.Any(t => ReferenceEquals(RootOf(t), folder)) && VersionOf(DefaultTracks().FirstOrDefault()) is { } chosen)
            Choose(chosen);
        DefaultVariantRequested?.Invoke(folder.Name);
    }

    public WorkRow Work { get; private set; }

    /// <summary>一覧を読み直して、作品の行が作り直された（お気に入り・サムネイルなど）。</summary>
    internal void Rebind(WorkRow row)
    {
        var picture = Work.Work.ThumbnailPath != row.Work.ThumbnailPath;
        Work = row;
        OnPropertyChanged(nameof(Work));
        OnPropertyChanged(nameof(Title));
        OnPropertyChanged(nameof(SummaryText));
        OnPropertyChanged(nameof(Credits));
        OnPropertyChanged(nameof(HasCredits));
        if (!picture)
            return;
        LargeJacket = null;
        _ = LoadJacketAsync();
    }

    /// <summary>1 曲ずつの作品が並ぶフォルダーを開いているときの、フォルダーの名前。</summary>
    public string? AlbumTitle { get; init; }

    /// <summary>1 曲ずつの作品が並ぶフォルダーで、曲から開いたときの、その曲の作品（フォルダーごと開いたら null）。</summary>
    internal string? OpenedTrackId { get; set; }

    public string Title => AlbumTitle ?? Work.DisplayName; // 2026-11-23: ファイル名そのもの（拡張子つき）

    /// <summary>この作品を再生しているプレイヤー（別の作品・再生していなければ null）。</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsNowPlaying), nameof(IsNotPlaying), nameof(SummaryText))]
    public partial PlayerViewModel? NowPlaying { get; set; }

    public bool IsNowPlaying => NowPlaying is not null;

    public bool IsNotPlaying => NowPlaying is null;

    /// <summary>作者（作者^名前 のフォルダーがあればその名前、なければ名前から読んだ作者・サークル）。</summary>
    public string Creator => AuthorFolders.Find(Work.Work.SourcePath)?.Name ?? Work.Author;

    public bool HasCreator => Creator.Length > 0;

    /// <summary>作品名の下の文（「作者  ·  12 曲」）。再生中は、代わりに曲の名前を出す。</summary>
    public string SummaryText => string.Join("  ·  ", new[] { Creator, TrackCountText }.Where(t => t.Length > 0));

    /// <summary>操作の段の、再生の位置の代わりに出す文（再生していないとき）。</summary>
    public string ResumeNote => CanResume ? $"続き: {ResumeText}" : "";

    /// <summary>曲の数（「12 曲」）。曲の一覧と同じく、出している版の曲を数える。</summary>
    public string TrackCountText => $"{Version?.Tracks.Count() ?? AllNodes.Count(n => n.IsAudio):N0} 曲";

    /// <summary>大きく出すジャケット（作品の表紙の画像を大きめに読んだもの。読めるまでは画面で一覧のサムネイルを下に重ねて出す）。</summary>
    [ObservableProperty]
    public partial BitmapSource? LargeJacket { get; private set; }

    /// <summary>作品の表紙の画像（中身のファイルにあれば）を大きめに読む。</summary>
    public async Task LoadJacketAsync()
    {
        if (Work.Work is not { ThumbnailMode: ThumbnailMode.Image, ThumbnailPath: { Length: > 0 } thumb })
        {
            // 1 曲だけの作品: 隣（フォルダーの曲を並べているときは、フォルダーの中）の画像
            if (Work.Work.Unit == WorkUnit.File
                && Scanning.WorkDetector.AudioCoverOf(AllNodes.Where(n => n.IsImage && n.Entry!.ZipEntry is null), n => n.Entry!.RelativePath) is { Entry: { } picture })
                LargeJacket = await Task.Run(() => _read(picture, MaxImageBytes) is { } bytes ? Decode(bytes, 800) : null);
            return;
        }
        if (Path.IsPathRooted(thumb)) // DLsite の表紙・自分で選んだサムネイル（作品の外に保存してある）
        {
            LargeJacket = await Task.Run(() => BytesOf(thumb) is { } bytes ? Decode(bytes, 800) : null);
            return;
        }
        var suffix = "\\" + thumb.Replace('/', '\\').TrimStart('\\');
        if (AllNodes.FirstOrDefault(n => n.IsImage && n.Entry!.ZipEntry is null
                && n.Entry.FullPath.Replace('/', '\\').EndsWith(suffix, StringComparison.OrdinalIgnoreCase))?.Entry is not { } entry)
            return;
        LargeJacket = await Task.Run(() => _read(entry, MaxImageBytes) is { } bytes ? Decode(bytes, 800) : null);
    }

    /// <summary>並べているファイル。</summary>
    internal IReadOnlyList<ContentEntry> Entries { get; }

    public IReadOnlyList<ContentNode> Roots { get; }

    public IEnumerable<ContentNode> AllNodes => Roots.SelectMany(r => r.Descendants().Prepend(r));

    /// <summary>曲（動画）を選んだ。曲の一覧と、何番目の何秒から再生するか。</summary>
    public event Action<IReadOnlyList<PlaylistItem>, int, double>? PlayRequested;

    public event Action? CloseRequested;

    /// <summary>作品の既定の曲の一覧を再生してほしい（true なら最初から、false なら続きから）。</summary>
    public event Action<bool>? PlayWorkRequested;

    /// <summary>続きの場所（「02 おやすみ（2 曲目）の 0:05 から」）。なければ null。</summary>
    public string? ResumeText { get; init; }

    public string CloseToolTip => "一覧に戻る（Esc）。再生は続きます";

    public bool CanResume => ResumeText is not null && IsDefaultShown;

    /// <summary>続きから再生（続きがなければ最初から）。</summary>
    [RelayCommand]
    private void Resume()
    {
        if (CanResume)
            PlayWorkRequested?.Invoke(false);
        else
            PlayFromStart();
    }

    [RelayCommand]
    private void PlayFromStart()
    {
        // 見ている版の曲だけを、並んでいる順に流す（作品の既定の一覧と同じなら、既定の一覧で）
        if (Version is { } version && !version.Tracks.SequenceEqual(DefaultTracks()))
            PlayRequested?.Invoke([.. version.Tracks.Select(Item)], 0, 0);
        else
            PlayWorkRequested?.Invoke(true);
    }

    /// <summary>ダブルクリック・Enter: 曲は再生、画像・テキスト・PDF は見る場所に出す、フォルダーは開く/閉じる。</summary>
    [RelayCommand]
    private async Task ActivateAsync(ContentNode? node)
    {
        if (node is null || node.IsGallery)
            return;
        if (node.IsFolder)
            node.IsExpanded = !node.IsExpanded;
        else if (node.IsPlayable)
            Play(node);
        else
            await ShowAsync(node);
    }

    /// <summary>フォルダーの曲を最初から再生する（中のフォルダーも含む。同じ曲の mp3 / wav は mp3）。</summary>
    [RelayCommand]
    private void PlayFolder(ContentNode? folder)
    {
        if (folder is null || !folder.IsFolder)
            return;
        var byPath = folder.Descendants().Where(n => n.IsAudio).ToDictionary(n => n.Entry!.RelativePath, StringComparer.OrdinalIgnoreCase);
        var tracks = PlaylistOrder.PreferMp3(byPath.Keys).Order(NaturalStringComparer.Instance).Select(p => byPath[p]).ToList();
        if (tracks.Count > 0)
            PlayRequested?.Invoke(tracks.Select(Item).ToList(), 0, 0);
    }

    [RelayCommand]
    private void Close() => CloseRequested?.Invoke();

    /// <summary>
    /// 曲を選んだ: 版の曲を上から順に並べ、その曲から再生する。「フォルダー」で見ているときと動画は、同じフォルダーのものだけ。
    /// </summary>
    public void Play(ContentNode node, double seconds = 0)
    {
        var siblings = Tab != ContentTab.Folders && node.IsAudio && VersionOf(node) is { } version ? version.Tracks.ToList()
            : (node.Parent?.Children ?? (IEnumerable<ContentNode>)Roots).Where(n => n.IsPlayable && n.Entry!.Category == node.Entry!.Category).ToList();
        PlayRequested?.Invoke(siblings.Select(Item).ToList(), siblings.IndexOf(node), seconds);
    }

    /// <summary>押した: 画像・テキスト・PDF なら見る場所に出す（曲は、ダブルクリックで再生）。</summary>
    public Task SelectAsync(ContentNode? node) => node is { IsPlayable: false } ? ShowAsync(node) : Task.CompletedTask;

    /// <summary>サムネイルの並びが画面に出た: 中の画像の小さな絵を順に読む（裏で。ZIP の中も展開しない）。</summary>
    [RelayCommand]
    private async Task LoadThumbnailsAsync(ContentNode? gallery)
    {
        if (gallery is not { IsGallery: true } || gallery.ThumbnailsRequested)
            return;
        gallery.ThumbnailsRequested = true;
        foreach (var image in gallery.Images)
        {
            if (!IsShown)
            {
                gallery.ThumbnailsRequested = false; // 画面を閉じた（また出したら続きから）
                return;
            }
            var entry = image.Entry!;
            image.Thumbnail ??= await Task.Run(() => _read(entry, MaxImageBytes) is { } bytes ? Decode(bytes, ThumbnailWidth) : null);
        }
    }

    private const int ThumbnailWidth = 240;

    /// <summary>再生中の曲に印を付け、そのフォルダーを開く。</summary>
    public void MarkCurrent(string? mediaPath)
    {
        ContentNode? playing = null;
        foreach (var node in AllNodes)
        {
            var current = mediaPath is not null && node.Entry is { } entry && string.Equals(entry.MediaPath, mediaPath, StringComparison.OrdinalIgnoreCase);
            node.IsCurrent = current;
            if (!current)
                continue;
            playing = node;
            ExpandTo(node);
        }
        if (ReferenceEquals(playing, CurrentTrack))
            return;
        // 開いたとき・見ている版から別の版の曲へ移ったときは、その版を出す（ほかの版を見ているだけなら、変えない）
        if (playing is not null && Version is { } shown && !shown.Tracks.Contains(playing) && (CurrentTrack is null || shown.Tracks.Contains(CurrentTrack)) && VersionOf(playing) is { } version)
            Choose(version);
        CurrentTrack = playing;
        OnPropertyChanged(nameof(CurrentTrack));
        _ = LoadCaptionsAsync();
        Alignment = Task.WhenAll(Panes.Select(p => p.AlignAsync()));
    }

    /// <summary>曲が変わって、台本を合わせ直す仕事（テストで待つ）。</summary>
    internal Task Alignment { get; private set; } = Task.CompletedTask;

    public static bool IsTextFile(string path) => TextExtensions.Contains(Path.GetExtension(path), StringComparer.OrdinalIgnoreCase);

    /// <summary>UTF-8（BOM あり・なし）・UTF-16（BOM）、どれでもなければ Shift_JIS として読む。</summary>
    public static string DecodeText(byte[] bytes) => TextDecoding.Decode(bytes);

    private static byte[]? BytesOf(string path)
    {
        try
        {
            return new FileInfo(path).Length > MaxImageBytes ? null : File.ReadAllBytes(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null; // 一覧のサムネイルのまま
        }
    }

    private static BitmapSource? Decode(byte[] bytes, int width)
    {
        try
        {
            var image = new BitmapImage();
            image.BeginInit();
            image.CacheOption = BitmapCacheOption.OnLoad;
            image.DecodePixelWidth = width; // プレビュー・サムネイルなので大きすぎる画像は縮めて読む
            image.StreamSource = new MemoryStream(bytes);
            image.EndInit();
            image.Freeze();
            return PhotoUpright.Apply(image, PhotoUpright.Of(bytes));
        }
        catch (Exception ex) when (ex is NotSupportedException or FileFormatException or InvalidOperationException or ArgumentException)
        {
            return null;
        }
    }

    private static PlaylistItem Item(ContentNode node) =>
        new(node.Entry!.MediaPath, node.Entry.RelativePath.Replace("\\", " / ", StringComparison.Ordinal));

    private static void ExpandTo(ContentNode node)
    {
        for (var parent = node.Parent; parent is not null; parent = parent.Parent)
            parent.IsExpanded = true;
    }

    /// <summary>パスの一覧から木を作る。フォルダーが先、それぞれ自然順。</summary>
    private static IReadOnlyList<ContentNode> Build(IReadOnlyList<ContentEntry> entries)
    {
        var top = new ContentNode("", null);
        var folders = new Dictionary<string, ContentNode>(StringComparer.OrdinalIgnoreCase) { [""] = top };
        ContentNode FolderOf(string path)
        {
            if (folders.TryGetValue(path, out var existing))
                return existing;
            var parent = FolderOf(Path.GetDirectoryName(path) ?? "");
            var folder = new ContentNode(Path.GetFileName(path), parent == top ? null : parent);
            parent.Children.Add(folder);
            return folders[path] = folder;
        }
        foreach (var entry in entries)
        {
            var parent = FolderOf(Path.GetDirectoryName(entry.RelativePath) ?? "");
            parent.Children.Add(new ContentNode(Path.GetFileName(entry.RelativePath), parent == top ? null : parent, entry));
        }
        Sort(top);
        return top.Children.ToList();
    }

    private static void Sort(ContentNode folder)
    {
        var sorted = folder.Children
            .OrderBy(n => n.IsFolder ? 0 : 1)
            .ThenBy(n => n.Name, NaturalStringComparer.Instance)
            .ToList();
        // 画像は 1 枚ずつの行にせず、サムネイルの並びの 1 行にまとめる（最初の画像の位置に置く）
        var images = sorted.Where(n => n.IsImage).ToList();
        if (images.Count > 0)
        {
            var at = sorted.IndexOf(images[0]);
            sorted.RemoveAll(n => n.IsImage);
            sorted.Insert(at, new ContentNode(images[0].Parent, images));
        }
        folder.Children.Clear();
        foreach (var child in sorted)
        {
            folder.Children.Add(child);
            if (child.IsFolder)
                Sort(child);
        }
    }
}
