using System.Windows.Input;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using MediaShelf.Core.Bundles;
using MediaShelf.Core.Model;

namespace MediaShelf.App.ViewModels;

/// <summary>「はじめの準備」の段。</summary>
public enum LibrarySetupStep
{
    Folders = 1,
    Skips,
    Names,

    /// <summary>種類（漫画・同人誌・ファンサイトなど）。</summary>
    Kinds,

    /// <summary>種類の中を、選んだ基準でさらに分ける。</summary>
    Splits,
    Check,

    /// <summary>決めた分け方で全部を見る。</summary>
    Result,
}

/// <summary>上に並べる段の名前。</summary>
public sealed record SetupStepRow(int No, string Label, bool IsCurrent, bool IsReached);

/// <summary>入れるフォルダー 1 つ。</summary>
public sealed partial class SetupFolderRow(string path) : ObservableObject
{
    public string Path { get; } = path;

    /// <summary>中身（「漫画 1,240 件・動画 30 件」）。読み終わるまで「…」。</summary>
    [ObservableProperty]
    public partial string Note { get; set; } = "…";

    [ObservableProperty]
    public partial bool IsReading { get; set; }
}

/// <summary>出さないフォルダー（の候補）1 つ。</summary>
public sealed partial class SetupSkipRow(string path, string why, string count, bool isOn, Action<SetupSkipRow> changed) : ObservableObject
{
    public string Path { get; } = path;

    public string Why { get; } = why;

    public string Count { get; } = count;

    [ObservableProperty]
    public partial bool IsOn { get; set; } = isOn;

    partial void OnIsOnChanged(bool value) => changed(this);
}

/// <summary>選択肢のボタン 1 つ。</summary>
public sealed partial class SetupWay(string label, string? help, Action choose) : ObservableObject
{
    public string Label { get; } = label;

    public string? Help { get; } = help;

    [ObservableProperty]
    public partial bool IsSelected { get; set; }

    public ICommand Choose { get; } = new RelayCommand(choose);
}

/// <summary>
/// 「名前の付け方」「種類」の左の 1 枚。付け方・所・フォルダーごとにまとめて選び、右の <see cref="SetupLineRow"/> で 1 つずつ変える
/// （2026-12-25 ユーザー「こういう時に選択できない」「中のファイル例とか見えないとなんだっけってなっちゃう」）。
/// </summary>
public sealed partial class SetupSortRow(string key, string title, string count, string examples, IReadOnlyList<SetupWay> ways, Func<IReadOnlyList<WorkRow>> covers,
    Func<IReadOnlyList<SetupLineRow>> lines, Action<SetupSortRow> look) : ObservableObject
{
    private IReadOnlyList<WorkRow>? _covers;
    private IReadOnlyList<SetupLineRow>? _lines;

    public string Key { get; } = key;

    public string Title { get; } = title;

    [ObservableProperty]
    public partial string Count { get; set; } = count;

    /// <summary>中のファイルの名前。</summary>
    public string Examples { get; } = examples;

    public IReadOnlyList<SetupWay> Ways { get; } = ways;

    public IReadOnlyList<WorkRow> Covers => _covers ??= covers();

    /// <summary>右に並べるフォルダー（初めて見たときに作る）。</summary>
    public IReadOnlyList<SetupLineRow> Lines => _lines ??= lines();

    public ICommand Look => field ??= new RelayCommand(() => look(this));

    /// <summary>なぜそう選んであるか・1 つずつ変えた数。</summary>
    [ObservableProperty]
    public partial string Why { get; set; } = "";

    /// <summary>言葉や知っている名前からは決められず、まだ選んでもいない。</summary>
    [ObservableProperty]
    public partial bool IsUnsure { get; set; }

    /// <summary>右に、このフォルダーを出している。</summary>
    [ObservableProperty]
    public partial bool IsLooking { get; set; }
}

/// <summary>右の 1 行（フォルダー 1 つ）。絵・数・ファイルの名前は、画面に出たときに作る。</summary>
public sealed partial class SetupLineRow(BundleFolder folder, string? read, Func<BundleFolder, IReadOnlyList<WorkRow>> covers, Func<SetupLineRow, IReadOnlyList<SetupWay>> ways) : ObservableObject, ISetupChoice
{
    private IReadOnlyList<WorkRow>? _covers;
    private string? _note;
    private string? _files;

    public BundleFolder Folder { get; } = folder;

    public string Name => Folder.Name;

    public string Tip => Folder.Path;

    public string Note => _note ??= (read is null || read == Folder.Name ? "" : $"名前は「{read}」・") + SetupCard.CountOf(Folder.AllItems());

    public string Files => _files ??= FilesOf(Folder.AllItems());

    public IReadOnlyList<WorkRow> Covers => _covers ??= covers(Folder);

    /// <summary>押したときに出す選択肢。</summary>
    public IReadOnlyList<SetupWay> Ways => ways(this);

    /// <summary>今の意味か種類。</summary>
    [ObservableProperty]
    public partial string Chosen { get; set; } = "";

    /// <summary>まとめて選んだものとは別に、これだけ選んだ。</summary>
    [ObservableProperty]
    public partial bool IsOwn { get; set; }

    internal static string FilesOf(IEnumerable<BundleItem> items) => string.Join("、", items.Take(4).Select(i => i.Name));
}

/// <summary>「できあがり」の左の 1 行（問いか、「ほかの N か所」の見出し）。</summary>
public abstract partial class SetupPartRow : ObservableObject;

/// <summary>「ほかの N か所」。押すと下に出す・しまう。</summary>
public sealed partial class SetupMoreRow(Action<SetupMoreRow> toggle) : SetupPartRow
{
    public ICommand Toggle => field ??= new RelayCommand(() => toggle(this));

    [ObservableProperty]
    public partial string Text { get; set; } = "";

    [ObservableProperty]
    public partial bool IsOpen { get; set; }
}

/// <summary>「カードのそろえ方」。全部のカードに効く決まりを、入り切りする。</summary>
public sealed class SetupShapeRow(IReadOnlyList<SetupSwitch> switches) : SetupPartRow
{
    public IReadOnlyList<SetupSwitch> Switches { get; } = switches;
}

/// <summary>入り切り 1 つと、その結果。</summary>
public sealed partial class SetupSwitch(string label, Action toggle) : ObservableObject
{
    public string Label { get; } = label;

    public ICommand Toggle { get; } = new RelayCommand(toggle);

    [ObservableProperty]
    public partial bool IsOn { get; set; }

    /// <summary>今どうなっているか。</summary>
    [ObservableProperty]
    public partial string Note { get; set; } = "";

    /// <summary>効くものがなければ出さない。</summary>
    [ObservableProperty]
    public partial bool IsShown { get; set; } = true;
}

/// <summary>分け方を選べるもの 1 つ（フォルダー・大きいカード・2 か所以上にいる人）。</summary>
/// <param name="path">フォルダーのパスか、大きいカード・人の Key。</param>
public sealed partial class SetupQuestionRow(string path, string title, ICommand look) : SetupPartRow
{
    public string Path { get; } = path;

    public string Title { get; } = title;

    /// <summary>右の「できあがり」を、このフォルダーの分だけにする。</summary>
    public ICommand Look { get; } = look;

    [ObservableProperty]
    public partial string Note { get; set; } = "";

    [ObservableProperty]
    public partial string Count { get; set; } = "";

    [ObservableProperty]
    public partial string Badge { get; set; } = "";

    [ObservableProperty]
    public partial bool IsUnsure { get; set; }

    /// <summary>右に、このフォルダーの分だけを出している。</summary>
    [ObservableProperty]
    public partial bool IsLooking { get; set; }

    [ObservableProperty]
    public partial IReadOnlyList<SetupWay> Ways { get; set; } = [];

    /// <summary>フォルダーに分けていない作品の分け方（フォルダーもあるときだけ、下の段に分ける）。</summary>
    [ObservableProperty]
    public partial IReadOnlyList<SetupWay> LooseWays { get; set; } = [];

    [ObservableProperty]
    public partial bool HasLoose { get; set; }
}

/// <summary>自分で足した種類 1 つ。押すと、名前を変えるか消すかを選ぶ。</summary>
public sealed record SetupOwnKind(string Name, IReadOnlyList<SetupWay> Ways) : ISetupChoice;

/// <summary>「できあがり」の 1 枚（まとまりか、その中の作品）。絵と説明は、画面に出たときに作る。</summary>
public sealed class SetupCard(string title, Func<string> note, string tip, Func<IReadOnlyList<WorkRow>> covers, Bundle? bundle, BundleItem? item)
{
    private IReadOnlyList<WorkRow>? _covers;

    public string Title { get; } = title;

    public string Note => field ??= note();

    public string Tip { get; } = tip;

    public IReadOnlyList<WorkRow> Covers => _covers ??= covers();

    public Bundle? Bundle { get; } = bundle;

    public BundleItem? Item { get; } = item;

    /// <summary>前に確かめたあとに増えたもの（「＋12」か「新しい」。なければ空）。</summary>
    public string Badge { get; init; } = "";

    /// <summary>分かれ方を直す札（「さらに分ける」で中を見ているときだけ）。</summary>
    public SetupFix? Fix { get; internal set; }

    /// <summary>同じ作品の、同じ並びのカードか。</summary>
    internal bool IsSame(SetupCard other) => Item == other.Item && Title == other.Title && Badge == other.Badge && Fix is null
        && (Bundle?.Items ?? []).SequenceEqual(other.Bundle?.Items ?? [], ReferenceEqualityComparer.Instance);

    /// <summary>種類の数え方（「動画 12 本」）。</summary>
    public static string CountOf(IEnumerable<BundleItem> items) => string.Join("・", items.GroupBy(i => i.Kind).OrderByDescending(g => g.Count()).Take(3).Select(g => g.Key switch
    {
        MediaKind.Video => $"動画 {g.Count():N0} 本",
        MediaKind.Audio => $"音声 {g.Count():N0} 件",
        MediaKind.Manga => $"本 {g.Count():N0} 冊",
        MediaKind.Game => $"ゲーム {g.Count():N0} 本",
        MediaKind.Image => $"画像 {g.Count():N0} 枚",
        _ => $"そのほか {g.Count():N0} 件",
    }));
}
