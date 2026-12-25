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

/// <summary>名前の付け方 1 つ（「作者^○○」）か、印のない名前が並ぶ所 1 つ。</summary>
public sealed partial class SetupNameRow : ObservableObject
{
    public SetupNameRow(string key, string title, string count, string examples, string why, NameMeaning guess, IReadOnlyList<string> names, IReadOnlyList<string> raw,
        Action<SetupNameRow, NameMeaning> choose)
    {
        (Key, Title, Count, Examples, Why, Guess, Names, Raw) = (key, title, count, examples, why, guess, names, raw);
        Ways = [.. LibrarySetupViewModel.Meanings.Select(m => new SetupWay(m.Label, m.What, () => choose(this, m.Meaning)))];
    }

    public string Key { get; }

    public string Title { get; }

    public string Count { get; }

    public string Examples { get; }

    public string Why { get; }

    public NameMeaning Guess { get; }

    /// <summary>読み取った名前（初めの何個か）と、元のフォルダーの名前。</summary>
    public IReadOnlyList<string> Names { get; }

    public IReadOnlyList<string> Raw { get; }

    public IReadOnlyList<SetupWay> Ways { get; }

    /// <summary>言葉や知っている名前からは決められず、まだ選んでもいない。</summary>
    [ObservableProperty]
    public partial bool IsUnsure { get; set; }

    public NameMeaning Meaning { get; private set; }

    public void Show(NameMeaning meaning, bool isChosen)
    {
        Meaning = meaning;
        IsUnsure = Guess == NameMeaning.None && !isChosen;
        for (var i = 0; i < Ways.Count; i++)
            Ways[i].IsSelected = LibrarySetupViewModel.Meanings[i].Meaning == meaning;
    }
}

/// <summary>「こう読み取ります」の 1 かたまり。</summary>
public sealed record SetupReading(string Label, string What, IReadOnlyList<string> Names);

/// <summary>「できあがり」の左の 1 行（問いか、「ほかの N か所」の見出し）。</summary>
public abstract partial class SetupPartRow : ObservableObject;

/// <summary>「ほかの N か所」。押すと下に出す・しまう。</summary>
public sealed partial class SetupMoreRow(ICommand toggle) : SetupPartRow
{
    public ICommand Toggle { get; } = toggle;

    [ObservableProperty]
    public partial string Text { get; set; } = "";

    [ObservableProperty]
    public partial bool IsOpen { get; set; }
}

/// <summary>分け方を選べるフォルダー 1 つ。</summary>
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
