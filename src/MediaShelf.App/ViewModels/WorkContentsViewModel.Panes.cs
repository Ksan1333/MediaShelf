using System.IO;
using System.Windows.Media.Imaging;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using MediaShelf.App.Services;
using MediaShelf.Core.Model;

namespace MediaShelf.App.ViewModels;

// 音声の画面の右の広い所（2026-12-23 ユーザー希望「２つ同時に表示したい（画像を２枚とか画像１枚テキスト１つとか）」）。
// ふだんは 1 つ。「横に並べる」か、右半分へ引いて落とすと 2 つになる。押したファイルは、最後にさわった方に出す。
public sealed partial class WorkContentsViewModel
{
    /// <summary>曲の文字起こし（なければ null）。ZIP の中の曲にはない。画面のスレッドでは呼ばない。</summary>
    public Func<string, IReadOnlyList<TimedLine>?>? Transcript { get; init; }

    /// <summary>ファイルを文字に起こせるか（文字起こしの機能を切っていれば false）。</summary>
    public bool AllowsTranscribe { get; init; }

    public ContentPane First { get; private set; }

    /// <summary>並べているとき、右の方。</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsSplit))]
    public partial ContentPane? Second { get; private set; }

    public bool IsSplit => Second is not null;

    public IEnumerable<ContentPane> Panes => Second is { } second ? [First, second] : [First];

    /// <summary>押したファイルを出す方。</summary>
    public ContentPane ActivePane => Second is { IsActive: true } second ? second : First;

    /// <summary>再生に合わせて、台本・字幕を送る。</summary>
    [ObservableProperty]
    public partial bool FollowsPlayback { get; set; } = true;

    /// <summary>テキストの文字の大きさ。</summary>
    [ObservableProperty]
    public partial double TextSize { get; set; } = DefaultTextSize;

    public const double DefaultTextSize = 15;

    partial void OnTextSizeChanged(double value) => TextSizeChanged?.Invoke(value);

    public event Action<double>? TextSizeChanged;

    [RelayCommand]
    private void LargerText() => TextSize = Math.Min(30, TextSize + 1);

    [RelayCommand]
    private void SmallerText() => TextSize = Math.Max(13, TextSize - 1);

    /// <summary>状態欄に出してほしい知らせ。</summary>
    public event Action<string>? Told;

    internal void Tell(string text) => Told?.Invoke(text);

    /// <summary>曲を文字に起こしてほしい。</summary>
    public event Action<IReadOnlyList<ContentNode>, bool>? TranscribeRequested;

    /// <summary>曲の途中から再生してほしい。</summary>
    public event Action<double>? SeekRequested;

    public void Activate(ContentPane pane)
    {
        foreach (var each in Panes)
            each.IsActive = ReferenceEquals(each, pane);
    }

    /// <summary>ファイルを、最後にさわった方に出す。見る場所に出せないファイルなら何もしない。</summary>
    [RelayCommand]
    public Task ShowAsync(ContentNode? node) => CanShow(node) ? ShowInAsync(ActivePane, node!) : Task.CompletedTask;

    /// <summary>ファイルを、もう片方に並べて出す（1 つだけなら、2 つに分ける）。</summary>
    [RelayCommand]
    private Task ShowBesideAsync(ContentNode? node)
    {
        if (!CanShow(node))
            return Task.CompletedTask;
        var pane = Second is null ? Split() : ReferenceEquals(ActivePane, First) ? Second : First;
        return ShowInAsync(pane, node!);
    }

    /// <summary>引いて落とした: right なら右の方（1 つだけなら、2 つに分ける）。</summary>
    public Task DropAsync(ContentNode node, bool right) =>
        CanShow(node) ? ShowInAsync(right ? Second ?? Split() : First, node) : Task.CompletedTask;

    /// <summary>2 つを、左と右に並べて出す。</summary>
    public async Task ShowPairAsync(ContentNode left, ContentNode right)
    {
        await ShowInAsync(First, left);
        await ShowInAsync(Second ?? Split(), right);
    }

    /// <summary>今の曲の字幕・文字起こしを出す。</summary>
    [RelayCommand]
    private Task ShowCurrentWordsAsync() => ShowAsync(CurrentTrack);

    public static bool CanShow(ContentNode? node) => node is { Entry: not null } && (node.IsImage || node.IsText || node.IsPdf || node.IsPlayable);

    internal Task ShowInAsync(ContentPane pane, ContentNode node)
    {
        Activate(pane);
        return pane.ShowAsync(node);
    }

    private ContentPane Split()
    {
        var pane = new ContentPane(this);
        Second = pane;
        return pane;
    }

    /// <summary>1 つを閉じる: 2 つなら残りの 1 つを広く、1 つだけならジャケットに戻す。</summary>
    internal void ClosePane(ContentPane pane)
    {
        if (Second is not { } second)
        {
            pane.Clear();
            return;
        }
        if (ReferenceEquals(pane, First))
        {
            First = second;
            OnPropertyChanged(nameof(First));
        }
        Second = null;
        pane.Clear();
        Activate(First);
    }

    /// <summary>画面を片付ける（PDF のファイルを放すなど）。</summary>
    internal void Release()
    {
        _lengths?.Cancel();
        foreach (var pane in Panes)
            pane.Clear();
    }

    /// <summary>開いているフォルダーと、見る場所に出しているもの（作品の中のパス）。</summary>
    internal sealed record View(bool Follows, IReadOnlyDictionary<string, bool> Open, IReadOnlyList<string?> Shown, ContentTab Tab, string? Version);

    internal View Remember() => new(FollowsPlayback, AllNodes.Where(n => n.IsFolder).ToDictionary(PlaceOf, n => n.IsExpanded, StringComparer.OrdinalIgnoreCase),
        [.. Panes.Select(p => p.Node?.Entry?.RelativePath)], Tab, Version?.Name);

    private static string PlaceOf(ContentNode folder) => folder.Parent is { } parent ? PlaceOf(parent) + "\\" + folder.Name : folder.Name;

    /// <summary>中のファイルが変わって作り直した: 前に開いていたフォルダーと、見る場所に出していたものを戻す。</summary>
    internal async Task RestoreAsync(View before)
    {
        FollowsPlayback = before.Follows;
        if (Versions.FirstOrDefault(v => v.Name == before.Version) is { IsChosen: false } version)
            Choose(version);
        Tab = before.Tab;
        foreach (var folder in AllNodes.Where(n => n.IsFolder).ToList())
            folder.IsExpanded = before.Open.GetValueOrDefault(PlaceOf(folder), folder.IsExpanded);
        for (var i = 0; i < before.Shown.Count; i++)
        {
            if (before.Shown[i] is { } path && AllNodes.FirstOrDefault(n => string.Equals(n.Entry?.RelativePath, path, StringComparison.OrdinalIgnoreCase)) is { } node)
                await ShowInAsync(i == 0 || First.IsJacket ? First : Second ?? Split(), node);
        }
        if (CurrentTrack is { } track)
            ExpandTo(track);
    }

    // ---- 読む ----

    internal BitmapSource? ReadImage(ContentEntry entry) => _read(entry, MaxImageBytes) is { } bytes ? Decode(bytes, 2000) : null;

    internal string? ReadText(ContentEntry entry) => _read(entry, MaxTextBytes) is { } bytes ? DecodeText(bytes) : null;

    internal List<ContentNode> ImagesBeside(ContentNode image) =>
        AllNodes.FirstOrDefault(n => n.IsGallery && n.Images.Contains(image))?.Images.ToList() ?? [image];

    // ---- 曲の字幕と文字起こし ----

    /// <summary>今再生している曲。</summary>
    public ContentNode? CurrentTrack { get; private set; }

    internal double PlayingSeconds => NowPlaying?.Position ?? 0;

    private readonly Dictionary<ContentNode, Task<TrackWords>> _words = [];

    /// <param name="IsFile">隣の字幕のファイルから読んだ。</param>
    /// <param name="OnlyTranslated">隣の字幕は、中国語か韓国語のものだけ。</param>
    internal sealed record TrackWords(IReadOnlyList<TimedLine> Lines, bool IsFile, bool OnlyTranslated = false);

    /// <summary>
    /// 曲の、時刻の付いた文（字幕のファイル、なければ文字起こし。どちらもなければ空）。
    /// 中国語か韓国語の字幕は、文字に起こせない曲でだけ使う（日本語の作品に、訳だけが付いていることがある）。
    /// </summary>
    internal Task<TrackWords> WordsOfAsync(ContentNode track)
    {
        if (_words.TryGetValue(track, out var known))
            return known;
        var (subtitles, canTranscribe) = (SubtitlesOf(track), CanTranscribe(track));
        return _words[track] = Task.Run(() =>
        {
            IReadOnlyList<TimedLine>? translated = null;
            foreach (var subtitle in subtitles)
            {
                if (ReadText(subtitle.Entry!) is not { } text || TimedText.Parse(text, subtitle.Name) is not { Count: > 0 } lines)
                    continue;
                if (!TimedText.IsTranslated(lines))
                    return new TrackWords(lines, IsFile: true);
                translated ??= lines;
            }
            if (track.Entry is { ZipEntry: null } entry && Transcript?.Invoke(entry.FullPath) is { Count: > 0 } spoken)
                return new(spoken, IsFile: false);
            return translated is null ? new([], IsFile: false) : canTranscribe ? new([], IsFile: false, OnlyTranslated: true) : new(translated, IsFile: true);
        });
    }

    /// <summary>曲と同じ名前の字幕（同じフォルダーにあるものを先に）。</summary>
    private List<ContentNode> SubtitlesOf(ContentNode track) =>
        [.. AllNodes.Where(n => n.Entry is not null && TimedText.IsTimedText(n.Name) && TimedText.BelongsTo(n.Name, track.Name))
            .OrderBy(n => ReferenceEquals(n.Parent, track.Parent) ? 0 : 1)];

    /// <summary>字幕のファイルの曲（再生中の曲・同じフォルダーの曲を先に）。</summary>
    internal ContentNode? TrackOf(ContentNode subtitle) =>
        AllNodes.Where(n => n.IsPlayable && TimedText.BelongsTo(subtitle.Name, n.Name))
            .OrderBy(n => ReferenceEquals(n, CurrentTrack) ? 0 : ReferenceEquals(n.Parent, subtitle.Parent) ? 1 : 2).FirstOrDefault();

    internal bool CanTranscribe(ContentNode? track) => AllowsTranscribe && track is { IsPlayable: true, Entry.ZipEntry: null };

    internal void AskTranscribe(ContentNode? track)
    {
        if (CanTranscribe(track))
            TranscribeRequested?.Invoke([track!], false);
    }

    /// <summary>選んだ曲・フォルダーの中の曲を、文字に起こす。</summary>
    [RelayCommand]
    private void TranscribeSelected(string? language)
    {
        var tracks = SelectedTracks.Where(CanTranscribe).ToList();
        if (tracks.Count > 0)
            TranscribeRequested?.Invoke(tracks, language == "en");
    }

    /// <summary>文字に起こし終えた: 出している文を読み直す。</summary>
    internal async Task RefreshWordsAsync(IReadOnlyCollection<string> paths)
    {
        foreach (var node in _words.Keys.Where(n => paths.Contains(n.Entry!.FullPath, StringComparer.OrdinalIgnoreCase)).ToList())
            _words.Remove(node);
        await LoadCaptionsAsync();
        foreach (var pane in Panes.ToList())
        {
            if (pane.Node is { IsPlayable: true } track && paths.Contains(track.Entry!.FullPath, StringComparer.OrdinalIgnoreCase))
                await pane.ShowAsync(track);
            else
                await pane.AlignAsync();
        }
    }

    /// <summary>再生の位置が進んだ。</summary>
    internal void Follow(double seconds)
    {
        FollowCaptions(seconds);
        foreach (var pane in Panes)
            pane.Follow(seconds);
    }

    /// <summary>曲の seconds 秒から再生する（今の曲なら、そこへ移る）。</summary>
    internal void PlayAt(ContentNode track, double seconds)
    {
        if (ReferenceEquals(track, CurrentTrack))
            SeekRequested?.Invoke(seconds);
        else
            Play(track, seconds);
    }
}
