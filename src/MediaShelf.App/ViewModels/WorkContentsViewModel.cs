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

    /// <summary>画像の小さな絵（サムネイルの並びが画面に出たときに読む）。</summary>
    [ObservableProperty]
    public partial BitmapSource? Thumbnail { get; set; }

    internal bool ThumbnailsRequested { get; set; }

    public string Name { get; }

    public ContentNode? Parent { get; }

    /// <summary>ファイルなら中身。フォルダーなら null。</summary>
    public ContentEntry? Entry { get; }

    public ObservableCollection<ContentNode> Children { get; } = [];

    public bool IsFolder => Entry is null && !IsGallery;

    public bool IsAudio => Entry?.Category == FileCategory.Audio;

    public bool IsPlayable => Entry?.Category is FileCategory.Audio or FileCategory.Video;

    public bool IsImage => Entry?.Category == FileCategory.Image;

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
/// 画像・テキストは右にプレビューする（ZIP の中も展開せずに読む）。ファイルは変えない。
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
    private int _previewVersion;

    public WorkContentsViewModel(WorkRow work, IReadOnlyList<ContentEntry> entries, Func<ContentEntry, long, byte[]?>? read = null)
    {
        Work = work;
        _read = read ?? LibraryService.ReadContent;
        Roots = Build(entries);
        // 最初は曲の入ったフォルダーまで開いておく
        foreach (var node in Roots.SelectMany(r => r.Descendants().Prepend(r)).Where(n => n.IsAudio))
            ExpandTo(node);
        PreviewTitle = "";
        // 同じ曲の別版のフォルダー（作品の既定の曲の一覧と同じ見分け方）
        var audio = PlaylistOrder.PreferMp3(entries.Where(e => e.Category == FileCategory.Audio).Select(e => e.RelativePath))
            .Order(NaturalStringComparer.Instance).ToList();
        Variants = PlaylistOrder.VariantFolders(audio);
        foreach (var root in Roots.Where(r => r.IsFolder))
            root.IsVariant = Variants.Contains(root.Name, StringComparer.OrdinalIgnoreCase);
        MarkDefaultVariant();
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
        DefaultVariantRequested?.Invoke(folder.Name);
    }

    public WorkRow Work { get; }

    public string Title => Work.DisplayName; // 2026-11-23: ファイル名そのもの（拡張子つき）

    // ---- 再生の画面（2026-11-12 ユーザー希望「音声はDlsiteみたいなUIで再生したい」）----
    // 左に大きなジャケット・作品名・作者・再生の操作、右に曲の木。この作品を再生中なら、左に再生の操作を出す（NowPlaying）。

    /// <summary>この作品を再生しているプレイヤー（別の作品・再生していなければ null）。</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsNowPlaying), nameof(IsNotPlaying))]
    public partial PlayerViewModel? NowPlaying { get; set; }

    public bool IsNowPlaying => NowPlaying is not null;

    public bool IsNotPlaying => NowPlaying is null;

    /// <summary>作者（作者^名前 のフォルダーがあればその名前、なければ名前から読んだ作者・サークル）。</summary>
    public string Creator => AuthorFolders.Find(Work.Work.SourcePath)?.Name ?? Work.Author;

    public bool HasCreator => Creator.Length > 0;

    /// <summary>曲の数（「12 曲」）。</summary>
    public string TrackCountText => $"{AllNodes.Count(n => n.IsAudio):N0} 曲";

    /// <summary>大きく出すジャケット（作品の表紙の画像を大きめに読んだもの。読めるまでは画面で一覧のサムネイルを下に重ねて出す）。</summary>
    [ObservableProperty]
    public partial BitmapSource? LargeJacket { get; private set; }


    /// <summary>作品の表紙の画像（中身のファイルにあれば）を大きめに読む。</summary>
    public async Task LoadJacketAsync()
    {
        if (Work.Work is not { ThumbnailMode: ThumbnailMode.Image, ThumbnailPath: { Length: > 0 } thumb })
            return;
        var suffix = "\\" + thumb.Replace('/', '\\').TrimStart('\\');
        if (AllNodes.FirstOrDefault(n => n.IsImage && n.Entry!.ZipEntry is null
                && n.Entry.FullPath.Replace('/', '\\').EndsWith(suffix, StringComparison.OrdinalIgnoreCase))?.Entry is not { } entry)
            return;
        LargeJacket = await Task.Run(() => _read(entry, MaxImageBytes) is { } bytes ? Decode(bytes, 800) : null);
    }

    /// <summary>左に出している画像・テキストを閉じて、ジャケットに戻す。</summary>
    [RelayCommand]
    private void ClosePreview()
    {
        _previewVersion++;
        (PreviewImage, PreviewText, PreviewTitle, IsPreviewLoading) = (null, null, "", false);
        foreach (var node in AllNodes.Where(n => n.IsSelected))
            node.IsSelected = false;
    }

    public IReadOnlyList<ContentNode> Roots { get; }

    public IEnumerable<ContentNode> AllNodes => Roots.SelectMany(r => r.Descendants().Prepend(r));

    /// <summary>曲（動画）を選んだ。曲の一覧と、何番目から再生するか。</summary>
    public event Action<IReadOnlyList<PlaylistItem>, int>? PlayRequested;

    public event Action? CloseRequested;

    /// <summary>作品の既定の曲の一覧を再生してほしい（true なら最初から、false なら続きから）。</summary>
    public event Action<bool>? PlayWorkRequested;

    /// <summary>続きの場所（「02 おやすみ（2 曲目）の 0:05 から」）。なければ null。</summary>
    public string? ResumeText { get; init; }

    public string CloseGlyph => "";

    public string CloseToolTip => "しまう（Esc）。再生中なら再生バーに戻り、再生は続く";

    public string HintText => "曲をダブルクリックすると、そのフォルダーの曲を順に再生します。画像・テキストは押すと左に大きく表示します（もう一度ジャケットに戻すには「×」）。上の取っ手を押し下げると再生バーに戻ります。";

    public bool CanResume => ResumeText is not null;

    /// <summary>続きから再生（続きがなければ最初から）。</summary>
    [RelayCommand]
    private void Resume() => PlayWorkRequested?.Invoke(!CanResume);

    [RelayCommand]
    private void PlayFromStart() => PlayWorkRequested?.Invoke(true);

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasPreview))]
    public partial BitmapSource? PreviewImage { get; private set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasPreview))]
    public partial string? PreviewText { get; private set; }

    [ObservableProperty]
    public partial string PreviewTitle { get; private set; }

    public bool HasPreview => PreviewImage is not null || PreviewText is not null;

    /// <summary>ダブルクリック・Enter: 曲は再生、画像・テキストはプレビュー、フォルダーは開く/閉じる。</summary>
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
            await PreviewAsync(node);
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
            PlayRequested?.Invoke(tracks.Select(Item).ToList(), 0);
    }

    [RelayCommand]
    private void Close() => CloseRequested?.Invoke();

    /// <summary>選んだ曲と同じフォルダーの曲（または動画）を順に並べ、その曲から再生する。</summary>
    public void Play(ContentNode node)
    {
        var siblings = (node.Parent?.Children ?? (IEnumerable<ContentNode>)Roots)
            .Where(n => n.IsPlayable && n.Entry!.Category == node.Entry!.Category)
            .ToList();
        PlayRequested?.Invoke(siblings.Select(Item).ToList(), siblings.IndexOf(node));
    }

    /// <summary>単一クリック: 画像・テキストならプレビューする。</summary>
    public Task SelectAsync(ContentNode? node) =>
        node is { Entry: not null, IsPlayable: false } ? PreviewAsync(node) : Task.CompletedTask;

    /// <summary>サムネイルを押した: その画像を選んでプレビューする。</summary>
    [RelayCommand]
    private Task ShowImageAsync(ContentNode? image)
    {
        if (image is not { IsImage: true })
            return Task.CompletedTask;
        foreach (var node in AllNodes)
            node.IsSelected = ReferenceEquals(node, image);
        return PreviewAsync(image);
    }

    /// <summary>サムネイルの並びが画面に出た: 中の画像の小さな絵を順に読む（裏で。ZIP の中も展開しない）。</summary>
    [RelayCommand]
    private async Task LoadThumbnailsAsync(ContentNode? gallery)
    {
        if (gallery is not { IsGallery: true } || gallery.ThumbnailsRequested)
            return;
        gallery.ThumbnailsRequested = true;
        foreach (var image in gallery.Images)
        {
            var entry = image.Entry!;
            image.Thumbnail ??= await Task.Run(() => _read(entry, MaxImageBytes) is { } bytes ? Decode(bytes, ThumbnailWidth) : null);
        }
    }

    private const int ThumbnailWidth = 240;

    /// <summary>再生中の曲に印を付け、そのフォルダーを開く。</summary>
    public void MarkCurrent(string? mediaPath)
    {
        foreach (var node in AllNodes)
        {
            var current = mediaPath is not null && node.Entry is { } entry && string.Equals(entry.MediaPath, mediaPath, StringComparison.OrdinalIgnoreCase);
            node.IsCurrent = current;
            if (current)
                ExpandTo(node);
        }
    }

    /// <summary>プレビューを読んでいる途中（2026-11-12。読み込み中の印を出す）。</summary>
    [ObservableProperty]
    public partial bool IsPreviewLoading { get; private set; }

    private async Task PreviewAsync(ContentNode node)
    {
        // プレビューできないファイル（PDF など）は黒い画面を出さず、ジャケットに戻す
        // （2026-11-13 ユーザー指摘「別のファイルを押すと別の黒い画面が差し込まれる。×を押すと消える画面」）
        if (!node.IsImage && !node.IsText)
        {
            ClosePreview();
            return;
        }
        var entry = node.Entry!;
        var version = ++_previewVersion;
        PreviewTitle = node.Name;
        IsPreviewLoading = true;
        try
        {
            await PreviewCoreAsync(node, entry, version);
        }
        finally
        {
            if (version == _previewVersion)
                IsPreviewLoading = false;
        }
    }

    private async Task PreviewCoreAsync(ContentNode node, ContentEntry entry, int version)
    {
        if (node.IsImage)
        {
            var image = await Task.Run(() => _read(entry, MaxImageBytes) is { } bytes ? Decode(bytes, 1600) : null);
            if (version != _previewVersion)
                return;
            (PreviewImage, PreviewText) = (image, image is null ? "この画像は表示できません" : null);
        }
        else
        {
            var text = await Task.Run(() => _read(entry, MaxTextBytes) is { } bytes ? DecodeText(bytes) : null);
            if (version != _previewVersion)
                return;
            (PreviewImage, PreviewText) = (null, text ?? "大きすぎるか、読めないファイルです");
        }
    }

    public static bool IsTextFile(string path) => TextExtensions.Contains(Path.GetExtension(path), StringComparer.OrdinalIgnoreCase);

    /// <summary>UTF-8（BOM あり・なし）・UTF-16（BOM）、どれでもなければ Shift_JIS として読む。</summary>
    public static string DecodeText(byte[] bytes)
    {
        if (bytes.Length >= 2 && ((bytes[0] == 0xFF && bytes[1] == 0xFE) || (bytes[0] == 0xFE && bytes[1] == 0xFF)))
            return new StreamReader(new MemoryStream(bytes), detectEncodingFromByteOrderMarks: true).ReadToEnd();
        try
        {
            return new UTF8Encoding(false, throwOnInvalidBytes: true).GetString(bytes).TrimStart('﻿');
        }
        catch (DecoderFallbackException)
        {
            return ZipNames.NameEncoding.GetString(bytes);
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
            return image;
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
