using System.IO;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using MediaShelf.App.Services;
using MediaShelf.Core.Model;

namespace MediaShelf.App.ViewModels;

/// <summary>音声の画面の曲の一覧に、何を並べるか。</summary>
public enum ContentTab { Tracks, Pictures, Scripts, Folders }

/// <summary>曲の版のボタン（mp3・wav・SEなし など）。</summary>
public sealed partial class VersionChoice(string name, IReadOnlyList<(string Name, IReadOnlyList<ContentNode> Tracks)> chapters) : ObservableObject
{
    public string Name => name;

    public IReadOnlyList<(string Name, IReadOnlyList<ContentNode> Tracks)> Chapters => chapters;

    public IEnumerable<ContentNode> Tracks => chapters.SelectMany(c => c.Tracks);

    [ObservableProperty]
    public partial bool IsChosen { get; set; }

    /// <summary>消すときの相手: 曲と、曲の隣の字幕。フォルダーの中身がそれだけなら、フォルダーごと。</summary>
    public IReadOnlyList<ContentNode> Parts { get; internal set; } = [];

    public bool CanDelete { get; internal set; }

    public string DeleteText => $"この版を削除（ごみ箱へ、{Tracks.Count():N0} 曲）";

    internal Action<VersionChoice>? DeleteRequested { get; set; }

    [RelayCommand]
    private void Delete() => DeleteRequested?.Invoke(this);
}

// 曲の一覧の中身（2026-12-23 ユーザー希望「音声の一覧が見にくいのでなんとかしてほしい」→「版を選んで、曲だけを並べる」に決定）。
// ふだんは、選んだ版の曲だけを番号・曲名・長さで並べる。画像と台本は別のタブ、元のフォルダーの形は「フォルダー」で見る。
public sealed partial class WorkContentsViewModel
{
    public IReadOnlyList<VersionChoice> Versions { get; private set; } = [];

    public bool ShowsVersions => Tab == ContentTab.Tracks && Versions.Count > 1;

    public VersionChoice? Version => Versions.FirstOrDefault(v => v.IsChosen);

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsTracksTab), nameof(IsPicturesTab), nameof(IsScriptsTab), nameof(IsFoldersTab), nameof(ShowsVersions))]
    public partial ContentTab Tab { get; set; }

    public bool IsTracksTab => Tab == ContentTab.Tracks;

    public bool IsPicturesTab => Tab == ContentTab.Pictures;

    public bool IsScriptsTab => Tab == ContentTab.Scripts;

    public bool IsFoldersTab => Tab == ContentTab.Folders;

    public string TracksTabText => $"曲 {(Version is { } version ? version.Tracks.Count() : 0) + _videos.Count:N0}";

    public string PicturesTabText => $"画像 {_galleries.Sum(g => g.Images.Count):N0}";

    public string ScriptsTabText => $"台本 {_scripts.Count + _subtitles.Count:N0}";

    public bool HasPictures => _galleries.Count > 0;

    public bool HasScripts => _scripts.Count + _subtitles.Count > 0;

    private List<ContentNode> _galleries = [], _videos = [], _scripts = [], _subtitles = [];

    [RelayCommand]
    private void ChooseTab(ContentTab tab) => Tab = tab;

    partial void OnTabChanged(ContentTab value)
    {
        Relist();
        _ = LoadLengthsAsync();
    }

    /// <summary>並べるものが変わった: 見えなくなるものを選んだままにしない。</summary>
    private void Relist()
    {
        ClearSelection();
        Focused = null;
        FillRows();
    }

    private void SortOut()
    {
        var nodes = AllNodes.ToList();
        var tracks = nodes.Where(n => n.IsAudio).ToDictionary(n => n.Entry!.RelativePath, StringComparer.OrdinalIgnoreCase);
        var paths = tracks.Keys.Order(NaturalStringComparer.Instance).ToList();
        Versions = [.. TrackVersions.Of(paths).Select(v => new VersionChoice(v.Name, [.. v.Chapters.Select(c => (c.Name, (IReadOnlyList<ContentNode>)[.. c.Tracks.Select(i => tracks[paths[i]])]))]))];
        _videos = [.. nodes.Where(n => n.IsPlayable && !n.IsAudio)];
        _galleries = [.. nodes.Where(n => n.IsGallery)];
        _scripts = [.. nodes.Where(n => (n.IsText || n.IsPdf) && !TimedText.IsTimedText(n.Name))];
        _subtitles = [.. nodes.Where(n => n.IsText && TimedText.IsTimedText(n.Name))];
        foreach (var chapter in Versions.SelectMany(v => v.Chapters).Append(("", _videos)))
        {
            // 名前に番号があればそれを、1 つもなければ並びの番号を出す
            var titles = chapter.Tracks.Select(t => TrackVersions.Title(t.Name)).ToList();
            var numbered = titles.Exists(t => t.Number is not null);
            for (var i = 0; i < titles.Count; i++)
                (chapter.Tracks[i].TrackNumber, chapter.Tracks[i].TrackTitle) = ($"{(numbered ? titles[i].Number : i + 1)}", titles[i].Name);
        }
        foreach (var version in Versions)
        {
            version.Parts = PartsOf(version);
            version.CanDelete = !Work.Work.IsKept && version.Parts.All(n => PathOf(n) is not null);
            version.DeleteRequested = v =>
            {
                if (v.CanDelete)
                    FileActionRequested?.Invoke("delete", v.Parts);
            };
        }
        (VersionOf(DefaultTracks().FirstOrDefault()) ?? Versions.FirstOrDefault())?.IsChosen = true;
    }

    private List<ContentNode> PartsOf(VersionChoice version)
    {
        var gone = version.Tracks.ToHashSet();
        var beside = gone.Select(t => (t.Parent, t.Name)).Concat(gone.Select(t => (t.Parent, Name: Path.GetFileNameWithoutExtension(t.Name)))).ToHashSet();
        gone.UnionWith(_subtitles.Where(s => beside.Contains((s.Parent, Path.GetFileNameWithoutExtension(s.Name)))));
        return [.. gone.Select(Whole).Distinct()];

        ContentNode Whole(ContentNode node)
        {
            while (node.Parent is { } folder && folder.Descendants().All(n => n.Entry is null || gone.Contains(n)))
                node = folder;
            return node;
        }
    }

    /// <summary>「続きから再生」で流す、作品の既定の曲の一覧（6.9）。</summary>
    private List<ContentNode> DefaultTracks()
    {
        var tracks = AllNodes.Where(n => n.IsAudio).ToDictionary(n => n.Entry!.RelativePath, StringComparer.OrdinalIgnoreCase);
        var paths = PlaylistOrder.PreferMp3(tracks.Keys).Order(NaturalStringComparer.Instance).ToList();
        return [.. PlaylistOrder.FirstVariant(paths, Roots.FirstOrDefault(r => r.IsDefaultVariant)?.Name).Select(i => tracks[paths[i]])];
    }

    /// <summary>曲の入っている版（今選んでいる版を先に）。</summary>
    private VersionChoice? VersionOf(ContentNode? track) =>
        track is null ? null : Version is { } now && now.Tracks.Contains(track) ? now : Versions.FirstOrDefault(v => v.Tracks.Contains(track));

    /// <summary>選んでいる版が、作品の既定の版か（違えば「続きから」は出さない）。</summary>
    private bool IsDefaultShown => Version is not { } version || DefaultTracks().FirstOrDefault() is not { } first || version.Tracks.Contains(first);

    /// <summary>版のボタンを押した。別版のフォルダー（SEなし など）なら、次からもその版を流す。</summary>
    [RelayCommand]
    private void ChooseVersion(VersionChoice? version)
    {
        if (version is null || version.IsChosen)
            return;
        Choose(version);
        if (version.Tracks.Select(RootOf).Where(r => r.IsVariant).Distinct().ToList() is [var folder])
            SetDefaultVariant(folder);
        OnPropertyChanged(nameof(CanResume));
        OnPropertyChanged(nameof(ResumeNote));
    }

    private void Choose(VersionChoice version)
    {
        foreach (var each in Versions)
            each.IsChosen = ReferenceEquals(each, version);
        OnPropertyChanged(nameof(Version));
        OnPropertyChanged(nameof(TracksTabText));
        OnPropertyChanged(nameof(SummaryText));
        if (Tab != ContentTab.Tracks)
            return;
        Relist();
        _ = LoadLengthsAsync();
    }

    private static ContentNode RootOf(ContentNode node)
    {
        while (node.Parent is { } parent)
            node = parent;
        return node;
    }

    private void FillRows()
    {
        Rows.Clear();
        switch (Tab)
        {
            case ContentTab.Tracks:
                foreach (var (name, tracks) in Version?.Chapters ?? [])
                    AddGroup(name.Length > 0 ? name : Version!.Chapters.Count > 1 ? "そのほか" : "", tracks);
                AddGroup(Version is null ? "" : "動画", _videos);
                break;
            case ContentTab.Pictures:
                foreach (var gallery in _galleries)
                    AddGroup(_galleries.Count > 1 ? PlaceOf(gallery) : "", [gallery]);
                break;
            case ContentTab.Scripts:
                AddGroup("", _scripts);
                AddGroup(_scripts.Count > 0 ? "字幕" : "", _subtitles);
                break;
            default:
                foreach (var root in Roots)
                    AddTree(root);
                break;
        }

        void AddGroup(string name, IReadOnlyList<ContentNode> nodes)
        {
            if (nodes.Count == 0)
                return;
            if (name.Length > 0)
                Rows.Add(ContentNode.Heading(name));
            foreach (var node in nodes)
            {
                node.IsFlat = true;
                Rows.Add(node);
            }
        }

        void AddTree(ContentNode node)
        {
            node.IsFlat = false;
            Rows.Add(node);
            if (!node.IsExpanded)
                return;
            foreach (var child in node.Children)
                AddTree(child);
        }

        static string PlaceOf(ContentNode gallery) => gallery.Parent is { } folder ? WorkContentsViewModel.PlaceOf(folder).Replace("\\", " / ", StringComparison.Ordinal) : "作品のフォルダー";
    }

    // ---- 曲の長さ ----

    /// <summary>曲の長さ（秒。読めなければ 0）を、分かったものから知らせる。画面のスレッドでは呼ばない。</summary>
    public Action<IReadOnlyList<ContentEntry>, Action<ContentEntry, double>, CancellationToken>? ReadLengths { get; init; }

    private CancellationTokenSource? _lengths;

    /// <summary>出している曲の長さを、裏で読む（一度読んだものは DB から出る）。</summary>
    internal async Task LoadLengthsAsync()
    {
        _lengths?.Cancel();
        if (ReadLengths is not { } read || Tab != ContentTab.Tracks || !IsShown)
            return;
        var due = Rows.Where(r => r is { IsPlayable: true, Length: ContentNode.UnknownLength }).ToDictionary(r => r.Entry!);
        if (due.Count == 0)
            return;
        using var stop = _lengths = new CancellationTokenSource();
        IProgress<(ContentEntry Track, double Seconds)> found = new Progress<(ContentEntry Track, double Seconds)>(f =>
            due[f.Track].Length = f.Seconds > 0 ? PlayerViewModel.Clock(f.Seconds) : ""); // 画面のスレッドに届く
        var cancel = stop.Token;
        try
        {
            await Task.Run(() => read([.. due.Keys], (track, seconds) => found.Report((track, seconds)), cancel));
        }
        finally
        {
            if (ReferenceEquals(_lengths, stop))
                _lengths = null;
        }
    }
}
