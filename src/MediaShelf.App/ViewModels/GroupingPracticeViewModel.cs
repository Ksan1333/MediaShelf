using System.IO;
using System.Text.RegularExpressions;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using MediaShelf.App.Services;
using MediaShelf.Core.Catalog;
using MediaShelf.Core.Model;
using MediaShelf.Scanning;

namespace MediaShelf.App.ViewModels;

/// <summary>練習のフォルダーの木の 1 行。Work は入った作品の番号（フォルダーなら 0。フォルダーそのものが作品なら、その番号）。</summary>
public sealed record GroupingPracticeLine(string Name, int Depth, bool IsFolder, int Work, string Note)
{
    public string Indent => new(' ', Depth * 4);
    public string Icon => IsFolder ? "📁" : "📄";
    public bool HasWork => Work > 0;
    public string WorkText => Work > 0 ? Work.ToString() : "";
}

/// <summary>練習の結果の作品（番号・題・種類・ファイルの数）。</summary>
public sealed record GroupingPracticeWork(int Number, string Title, string Kind, int Files)
{
    public string FilesText => Files == 1 ? "ファイル 1 つ" : $"ファイル {Files} つ";
}

/// <summary>練習の結果のカード（グループ）。</summary>
public sealed record GroupingPracticeGroup(string Label, IReadOnlyList<GroupingPracticeWork> Works)
{
    public string CountText => $"{Works.Count} 件";
}

/// <summary>やってみようの 1 段。</summary>
public sealed partial class GroupingPracticeStep(string text) : ObservableObject
{
    public string Text { get; } = text;

    [ObservableProperty]
    public partial bool IsDone { get; set; }
}

/// <summary>練習で選べるもの（値と見出し）。</summary>
public sealed record GroupingPracticeChoice<T>(T Value, string Label);

/// <summary>練習の右クリックの 1 項目（v0.76.0）。Run が null なら区切り線。</summary>
public sealed record GroupingPracticeMenuItem(string Label, bool IsChecked, Action? Run)
{
    public bool IsSeparator => Run is null;

    public static GroupingPracticeMenuItem Separator { get; } = new("", false, null);
}

/// <summary>
/// ガイド「作品のまとめ方」「一覧のグループ」の練習（v0.75.0。2026-11-05 ユーザー希望: 全部のまとめ方を実際に試して、どうまとまるのかを見せる。グループも）。
/// 架空のフォルダーの木（メモリの中だけ。ファイルには触れない）に、本番と同じ作品の判定（WorkDetector）とグループの付け方（AutoGrouping）を当てる。
/// 木のファイルの横の番号が、入った作品の番号。右の結果のカードは「グループで表示」の分け方。
/// v0.76.0（2026-11-06 ユーザー指摘「押せない札がある」「ごちゃごちゃ」）: 左の欄をやめて 2 列にし、木の右クリックでまとめ方、一覧の右クリックでグループを変える。
/// </summary>
public sealed partial class GroupingPracticeViewModel : ObservableObject
{
    public const string MangaFolder = "30_manga";
    public const string MusicFolder = "40_music";
    public const string FanFolder = @"30_manga\架空作者A\fan";
    public const string AlbumFolder = @"40_music\架空のアーティスト\架空のアルバム";
    private const string RootName = "ライブラリ";

    private static readonly IReadOnlyList<Regex> FanTemplates =
        FolderFormats.FanPosts.Templates.Select(FolderFormats.Compile).OfType<Regex>().ToList();

    private bool _resetting;

    public GroupingPracticeViewModel() => Reset();

    public IReadOnlyList<GroupingPracticeChoice<string>> Places { get; } =
        [new(MangaFolder, "ドキュメント（30_manga）"), new(MusicFolder, "音声（40_music）")]; // v0.78.0: アプリのメディアの名前にそろえた

    public IReadOnlyList<GroupingPracticeChoice<int>> Depths { get; } =
        [new(FolderGrouping.Leaf, "いちばん下のフォルダー"), new(1, "1 階層目"), new(2, "2 階層目"), new(3, "3 階層目")];

    public IReadOnlyList<GroupingPracticeChoice<GroupBy>> GroupChoices { get; } =
    [
        new(GroupBy.Auto, "おまかせ"), new(GroupBy.TopFolder, "いちばん上のフォルダー"), new(GroupBy.Folder, "フォルダー"),
        new(GroupBy.Kind, "種類"), new(GroupBy.None, "なし"),
    ];

    public IReadOnlyList<GroupingPracticeStep> Steps { get; } =
    [
        new("① 木を右クリック →「フォルダーごと」（画集が 1 作品に。深さも変えてみる）"),
        new("② 木を右クリック →「番号だけ違う → 1 作品」（連作の 3 枚が 1 作品に）"),
        new("③ 番号を付けたまま、木を右クリック →「拡張子だけ違う → 1 作品」（短編の PDF と表紙が 1 作品に戻る）"),
        new("④ 木を右クリック →「fan をファンサイト（投稿ごと）にする」（投稿ごとに 1 作品）"),
        new("⑤ 上の「音声」を押して、木を右クリック →「アルバムを音楽フォルダーにする」（1 曲ずつに）"),
        new("⑥ 一覧を右クリック →「いちばん上のフォルダー」（作家・ジャンルごとのカード）"),
        new("⑦ 一覧を右クリック →「フォルダー」「種類」「なし」でも見る"),
    ];

    [ObservableProperty]
    public partial GroupingPracticeChoice<string> Place { get; set; } = null!;

    [ObservableProperty]
    public partial bool ByFolder { get; set; }

    [ObservableProperty]
    public partial GroupingPracticeChoice<int> Depth { get; set; } = null!;

    [ObservableProperty]
    public partial bool Numbered { get; set; }

    [ObservableProperty]
    public partial bool Siblings { get; set; }

    [ObservableProperty]
    public partial bool FanFormat { get; set; }

    [ObservableProperty]
    public partial bool MusicFolderOn { get; set; }

    [ObservableProperty]
    public partial GroupingPracticeChoice<GroupBy> Group { get; set; } = null!;

    [ObservableProperty]
    public partial IReadOnlyList<GroupingPracticeLine> Tree { get; private set; } = [];

    [ObservableProperty]
    public partial IReadOnlyList<GroupingPracticeGroup> Groups { get; private set; } = [];

    [ObservableProperty]
    public partial string Summary { get; private set; } = "";

    [ObservableProperty]
    public partial string Message { get; private set; } = "";

    public bool IsManga => Place?.Value == MangaFolder;

    public bool IsMusic => !IsManga;

    /// <summary>今の設定の説明（メディアの歯車の「作品のまとめ方」と同じ言い方）。</summary>
    public string SettingText
    {
        get
        {
            var parts = new List<string> { Grouping is { } grouping ? grouping.Describe() : FolderGrouping.Auto.Describe() };
            if (IsManga && FanFormat)
                parts.Add("fan の形式: ファンサイト（投稿ごと）");
            if (IsMusic && MusicFolderOn)
                parts.Add("アルバム: 音楽フォルダー");
            return string.Join("　／　", parts);
        }
    }

    public bool AllDone => Steps.All(s => s.IsDone);

    /// <summary>下に出す「次にやること」（全部済んだら空）。</summary>
    public string NextStep => Steps.FirstOrDefault(s => !s.IsDone) is { } step ? "次: " + step.Text : "";

    public string StepProgress => $"やってみよう {Steps.Count(s => s.IsDone)} / {Steps.Count}";

    public string GroupText => "グループで表示: " + Group.Label;

    /// <summary>木の右クリック（作品のまとめ方・形式・音楽フォルダー）。</summary>
    public IReadOnlyList<GroupingPracticeMenuItem> TreeMenu()
    {
        var items = new List<GroupingPracticeMenuItem> { new("おまかせ（何も付けない）", Grouping is null, UseAuto) };
        foreach (var depth in Depths)
            items.Add(new($"フォルダーごと（{depth.Label}）", ByFolder && Depth == depth, () => PickDepth(depth)));
        items.Add(new("番号だけ違う → 1 作品", Numbered, () => Numbered = !Numbered));
        items.Add(new("拡張子だけ違う → 1 作品", Siblings, () => Siblings = !Siblings));
        items.Add(GroupingPracticeMenuItem.Separator);
        items.Add(IsManga
            ? new("fan をファンサイト（投稿ごと）にする", FanFormat, () => FanFormat = !FanFormat)
            : new("アルバムを音楽フォルダーにする", MusicFolderOn, () => MusicFolderOn = !MusicFolderOn));
        return [.. items, .. CommonMenu()];
    }

    /// <summary>一覧の右クリック（グループで表示）。</summary>
    public IReadOnlyList<GroupingPracticeMenuItem> CardMenu() =>
        [.. GroupChoices.Select(c => new GroupingPracticeMenuItem(c.Label, Group == c, () => Group = c)), .. CommonMenu()];

    private IEnumerable<GroupingPracticeMenuItem> CommonMenu() =>
    [
        GroupingPracticeMenuItem.Separator,
        .. Places.Select(p => new GroupingPracticeMenuItem(p.Label + "を見る", Place == p, () => Place = p)),
        new("最初からやり直す", false, Reset),
    ];

    /// <summary>フォルダーごとの深さを選ぶ（同じ深さをもう一度選ぶと外す）。</summary>
    private void PickDepth(GroupingPracticeChoice<int> depth)
    {
        if (ByFolder && Depth == depth)
        {
            ByFolder = false;
            return;
        }
        Depth = depth; // フォルダーごとが外れているあいだは何も起きない
        ByFolder = true;
    }

    /// <summary>まとめ方のチェックを全部外す（おまかせ）。</summary>
    private void UseAuto()
    {
        _resetting = true;
        ByFolder = Numbered = Siblings = false;
        _resetting = false;
        Changed(null, "おまかせ: ZIP・PDF は 1 つずつ、画像は 1 枚ずつ、アルバムのフォルダーは 1 作品");
    }

    /// <summary>今のチェックのまとめ方（チェックなしはおまかせ = null）。</summary>
    private FolderGrouping? Grouping
    {
        get
        {
            var rules = (ByFolder ? GroupingRules.Folder : GroupingRules.None)
                | (Numbered ? GroupingRules.NumberedNames : GroupingRules.None)
                | (Siblings ? GroupingRules.ExtensionSiblings : GroupingRules.None);
            return rules == GroupingRules.None ? null : new FolderGrouping(rules, ByFolder ? Depth.Value : FolderGrouping.Leaf);
        }
    }

    [RelayCommand]
    private void Reset()
    {
        _resetting = true;
        Place = Places[0];
        ByFolder = Numbered = Siblings = FanFormat = MusicFolderOn = false;
        Depth = Depths[0];
        Group = GroupChoices[0];
        foreach (var step in Steps)
            step.IsDone = false;
        _resetting = false;
        Recompute();
        Message = "左の木を右クリックすると作品のまとめ方、右の一覧を右クリックするとグループを変えられます。番号 = 入った作品です。ファイルには触れません。";
        StepsChanged();
    }

    [RelayCommand]
    private void PickPlace(GroupingPracticeChoice<string>? place)
    {
        if (place is not null)
            Place = place;
    }

    [RelayCommand]
    private void PickGroup(GroupingPracticeChoice<GroupBy>? group)
    {
        if (group is not null)
            Group = group;
    }

    partial void OnPlaceChanged(GroupingPracticeChoice<string> value)
    {
        OnPropertyChanged(nameof(IsManga));
        OnPropertyChanged(nameof(IsMusic));
        Changed(null, value.Value == MusicFolder ? "音声（40_music）を見ています（音楽フォルダーを試せます）" : "ドキュメント（30_manga）を見ています");
    }

    partial void OnByFolderChanged(bool value) => Changed(value ? 0 : null,
        value ? $"フォルダーごと（{Depth.Label}）: 同じフォルダーのファイルが 1 作品になります。ZIP が並ぶ作家のフォルダーも 1 つにまとまるので、ZIP には向きません"
              : "フォルダーごとを外しました");

    partial void OnDepthChanged(GroupingPracticeChoice<int> value)
    {
        if (ByFolder)
            Changed(0, $"フォルダーごと（{value.Label}）: 付けたフォルダー（30_manga）から数えて、その深さのフォルダーが 1 作品です");
    }

    partial void OnNumberedChanged(bool value) => Changed(value ? 1 : null,
        value ? "番号の名前をまとめる: 名前が同じで番号だけ違う画像が 1 作品になります" : "番号の名前をまとめるを外しました");

    partial void OnSiblingsChanged(bool value) => Changed(value && (ByFolder || Numbered) ? 2 : null,
        value ? "同じ名前の別の拡張子: 名前が同じで拡張子だけ違うファイル（PDF と表紙、動画と字幕など）を 1 作品にします。ほかのチェックを付けると別々になるので、そのときに付けます" : "同じ名前の別の拡張子を外しました（ほかのチェックがあると、PDF と表紙が別々になります）");

    partial void OnFanFormatChanged(bool value) => Changed(value ? 3 : null,
        value ? "形式「ファンサイト（投稿ごと）」: 日付と題が同じ画像が、投稿ごとに 1 作品になります（年のフォルダーの中も）" : "形式を外しました");

    partial void OnMusicFolderOnChanged(bool value) => Changed(value ? 4 : null,
        value ? "音楽フォルダー: アルバムのフォルダーを 1 作品にせず、1 曲ずつの作品にします" : "音楽フォルダーを外しました（アルバムが 1 作品）");

    partial void OnGroupChanged(GroupingPracticeChoice<GroupBy> value) => Changed(value.Value switch
    {
        GroupBy.TopFolder => 5,
        GroupBy.Folder or GroupBy.Kind or GroupBy.None => 6,
        _ => null,
    }, value.Value switch
    {
        GroupBy.TopFolder => "いちばん上のフォルダー: 作家・ジャンルのフォルダーごとに 1 枚のカード。中の fan や年のフォルダーの作品も同じカードに入ります（番号の分類フォルダー 30_manga は飛ばす）",
        GroupBy.Folder => "フォルダー: 作品のすぐ上のフォルダーごと（細かく分かれます）",
        GroupBy.Kind => "種類: 画像・ドキュメント・音声… ごと",
        GroupBy.None => "なし: 分けずに並べます",
        _ => "おまかせ: シリーズ名（巻が 2 つ以上）、ほかは親フォルダーでまとめます",
    });

    private void Changed(int? step, string message)
    {
        if (_resetting)
            return;
        Recompute();
        if (step is { } index)
            Steps[index].IsDone = true;
        var counts = $"（{Summary}）";
        Message = AllDone ? $"{message}{counts}。全部試せました。本番はメディアの歯車の「作品のまとめ方」と、一覧の右クリックの「グループで表示」です" : message + counts;
        StepsChanged();
    }

    private void StepsChanged()
    {
        OnPropertyChanged(nameof(AllDone));
        OnPropertyChanged(nameof(NextStep));
        OnPropertyChanged(nameof(StepProgress));
    }

    /// <summary>本番と同じ判定とグループの付け方で、木と結果を作り直す。</summary>
    private void Recompute()
    {
        var place = Place.Value;
        var root = SampleTree();
        var top = root.Directories.First(d => d.RelativePath == place);
        var shown = new ScannedDirectory("", "");
        shown.Directories.Add(top);
        var grouping = Grouping;
        var candidates = WorkDetector.Detect(shown, null,
            path => MusicFolderOn && IsUnder(path, AlbumFolder),
            path => FanFormat && IsUnder(path, FanFolder) ? FanTemplates : null,
            path => grouping is not null && IsUnder(path, place) ? new GroupingAt(grouping, place) : null);

        // 作品に番号を付ける（木の上からの順）
        var order = Lines(top).Where(l => !l.IsFolder).Select(l => l.Path).ToList();
        var ordered = candidates
            .OrderBy(c => c.Assets.Select(a => order.IndexOf(a.RelativePath)).Where(i => i >= 0).DefaultIfEmpty(int.MaxValue).Min())
            .ToList();
        var numberOf = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var works = new List<(WorkCandidate Candidate, GroupingPracticeWork Work)>();
        foreach (var (candidate, index) in ordered.Select((c, i) => (c, i + 1)))
        {
            foreach (var asset in candidate.Assets)
                numberOf[asset.RelativePath] = index;
            if (candidate.Unit == WorkUnit.Folder)
                numberOf[candidate.SourcePath] = index;
            works.Add((candidate, new GroupingPracticeWork(index, candidate.Title, KindLabels.For(candidate.Kind), Math.Max(1, candidate.Assets.Count))));
        }

        Tree = Lines(top)
            .Select(l => new GroupingPracticeLine(l.Name, l.Depth, l.IsFolder, numberOf.GetValueOrDefault(l.Path), l.Note))
            .ToList();

        var rows = works.Select(w => (w.Work, Row: new WorkRow(new WorkSummary("p" + w.Work.Number, "practice", w.Candidate.SourcePath,
            w.Candidate.Unit, w.Candidate.Kind, w.Candidate.Title, AgeRating.Unrated, false, w.Candidate.Reason, Availability.Online,
            w.Candidate.SizeBytes, DateTime.UnixEpoch), RootName, RootState.Online))).ToList();
        var groupBy = Group.Value == GroupBy.Auto && AutoGrouping.IsMixed(rows.Select(r => r.Row).ToList()) ? GroupBy.Kind : Group.Value;
        if (groupBy == GroupBy.Auto)
            AutoGrouping.Assign(rows.Select(r => r.Row).ToList());
        else
            foreach (var (_, row) in rows)
                row.GroupLabel = groupBy switch
                {
                    GroupBy.Kind => row.KindLabel,
                    GroupBy.Folder => row.LocationLabel,
                    GroupBy.TopFolder => AutoGrouping.TopFolderLabel(row.Work.SourcePath, [], RootName),
                    _ => "（分けない）",
                };
        Groups = rows
            .GroupBy(r => r.Row.GroupLabel)
            .Select(g => new GroupingPracticeGroup(g.Key, g.Select(r => r.Work).ToList()))
            .ToList();
        Summary = $"作品 {works.Count} 件・カード {Groups.Count} 枚";
        OnPropertyChanged(nameof(SettingText));
        OnPropertyChanged(nameof(GroupText));
    }

    private static bool IsUnder(string path, string folder) =>
        string.Equals(path, folder, StringComparison.OrdinalIgnoreCase) || path.StartsWith(folder + "\\", StringComparison.OrdinalIgnoreCase);

    private sealed record Line(string Path, string Name, int Depth, bool IsFolder, string Note);

    private static IEnumerable<Line> Lines(ScannedDirectory folder, int depth = 0)
    {
        yield return new Line(folder.RelativePath, folder.Name, depth, true, Notes.GetValueOrDefault(folder.RelativePath, ""));
        foreach (var sub in folder.Directories)
            foreach (var line in Lines(sub, depth + 1))
                yield return line;
        foreach (var file in folder.Files)
            yield return new Line(file.RelativePath, file.Name, depth + 1, false, "");
    }

    private static readonly IReadOnlyDictionary<string, string> Notes = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
    {
        [@"30_manga\架空作者A"] = "作家",
        [@"30_manga\架空作者B"] = "作家",
        [@"30_manga\@ジャンル^架空"] = "ジャンル",
        [FanFolder] = "ファンサイトの画像",
        [AlbumFolder] = "アルバム",
    };

    /// <summary>架空のフォルダーの木（ファイルは作らない）。</summary>
    public static ScannedDirectory SampleTree()
    {
        var root = new ScannedDirectory("", "");
        var manga = Folder(root, MangaFolder);
        var a = Folder(manga, "架空作者A");
        Files(a, "202401 架空のまんが 第1巻.zip", "202402 架空のまんが 第2巻.zip");
        Files(Folder(a, "架空の画集"), "01.jpg", "02.jpg", "03.jpg");
        Files(Folder(Folder(a, "fan"), "2024"), "2024-03-01_架空の投稿_0.jpg", "2024-03-01_架空の投稿_1.jpg", "2024-03-08_次の投稿_0.jpg");
        var b = Folder(manga, "架空作者B");
        Files(b, "架空の短編.pdf", "架空の短編.jpg", "架空の連作_01.jpg", "架空の連作_02.jpg", "架空の連作_03.jpg");
        Files(Folder(manga, "@ジャンル^架空"), "架空作者C - 架空の読み切り.zip", "架空作者D - 架空の合同誌.zip");
        var music = Folder(root, MusicFolder);
        var artist = Folder(music, "架空のアーティスト");
        Files(Folder(artist, "架空のアルバム"), "01 架空の曲.mp3", "02 次の曲.mp3", "03 最後の曲.mp3", "cover.jpg");
        Files(artist, "架空のシングル.mp3");
        return root;
    }

    private static ScannedDirectory Folder(ScannedDirectory parent, string name)
    {
        var folder = new ScannedDirectory(parent.RelativePath.Length == 0 ? name : parent.RelativePath + "\\" + name, name);
        parent.Directories.Add(folder);
        return folder;
    }

    private static void Files(ScannedDirectory folder, params string[] names)
    {
        foreach (var name in names)
        {
            var category = FileClassifier.Classify(name);
            folder.Files.Add(new ScannedFile(folder.RelativePath + "\\" + name, name, 1 << 20, new DateTime(2024, 3, 1, 0, 0, 0, DateTimeKind.Utc),
                category, category == FileCategory.Archive ? new ZipSummary(24, 24, 0, 0, 0, 0) : null));
        }
    }
}
