using System.Collections.ObjectModel;
using System.Globalization;
using System.Windows.Input;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using MediaShelf.Core.Bundles;
using MediaShelf.Core.Model;

namespace MediaShelf.App.ViewModels;

/// <summary>押すと選択肢のメニューを出すもの（フォルダー 1 つ・分かれたもの・作品 1 つ）。</summary>
public interface ISetupChoice
{
    IReadOnlyList<SetupWay> Ways { get; }
}

/// <summary>見出しの付いた、選択肢の並び（「すぐ分かる」の基準・「エロかどうか」の絞り込み）。</summary>
public sealed record SetupWayGroup(string Label, IReadOnlyList<SetupWay> Ways);

/// <summary>「さらに分ける」の右に並べる、選んだ基準 1 つ（境目や言葉・読んだ具合・分かれたもの）。</summary>
public sealed partial class SetupSplitRow : ObservableObject
{
    private readonly LibrarySetupViewModel _owner;

    internal SetupSplitRow(LibrarySetupViewModel owner, string kind, SplitAbout about)
    {
        (_owner, Kind, About) = (owner, kind, about);
        Remove = new RelayCommand(() => owner.ToggleSplit(By));
        AddWord = new RelayCommand(() =>
        {
            var word = NewWord.Trim();
            NewWord = "";
            if (word.Length > 0)
                owner.AddSplitWord(this, word);
        });
        Read = new RelayCommand(() => owner.ReadSplit(this));
        Stop = new RelayCommand(owner.StopReading);
    }

    internal string Kind { get; }

    internal SplitAbout About { get; }

    public SplitBy By => About.By;

    public string Title => About.Label;

    public string Help => About.Help;

    /// <summary>この基準をやめる。</summary>
    public ICommand Remove { get; }

    // ---- 境目 ----

    public bool HasEdge => Splits.HasEdge(By);

    public string EdgeUnit => By == SplitBy.Pages ? "ページ以上を分ける" : "MB 以上を分ける";

    [ObservableProperty]
    public partial string EdgeText { get; set; } = "";

    internal int Edge { get; private set; }

    partial void OnEdgeTextChanged(string value)
    {
        if (int.TryParse(value.Trim(), NumberStyles.AllowThousands, CultureInfo.CurrentCulture, out var edge) && edge is > 0 and <= 1_000_000 && edge != Edge)
        {
            Edge = edge;
            _owner.SetSplitEdge(this, edge);
        }
    }

    internal void ShowEdge(int edge)
    {
        if (!HasEdge || edge == Edge)
            return; // 打っている途中の字は変えない
        Edge = edge;
        EdgeText = edge.ToString(CultureInfo.CurrentCulture);
    }

    /// <summary>打つのをやめたとき: 数でない字や空のままなら、使っている境目に戻す。</summary>
    public void RestoreEdge() => EdgeText = Edge.ToString(CultureInfo.CurrentCulture);

    // ---- 言葉・タグ ----

    public bool HasWords => Splits.HasWords(By);

    public string WordHint => By == SplitBy.Tags ? "タグの名前" : "名前に入っている言葉";

    /// <summary>入れた言葉（押すと外す）。</summary>
    [ObservableProperty]
    public partial IReadOnlyList<SetupWay> Words { get; set; } = [];

    [ObservableProperty]
    public partial string NewWord { get; set; } = "";

    public ICommand AddWord { get; }

    /// <summary>よく出てくるもの（押すと足し、もう一度押すと外す）。</summary>
    [ObservableProperty]
    public partial IReadOnlyList<SetupWay> Suggestions { get; set; } = [];

    // ---- 読んだ具合 ----

    /// <summary>「まだ見ていないものが、本 1,204 冊あります」。何もなければ空。</summary>
    [ObservableProperty]
    public partial string Status { get; set; } = "";

    [ObservableProperty]
    public partial bool IsReading { get; set; }

    [ObservableProperty]
    public partial double Percent { get; set; }

    /// <summary>「残りを見る（およそ 25 分）」（押せないときは空）。</summary>
    [ObservableProperty]
    public partial string ReadLabel { get; set; } = "";

    public ICommand Read { get; }

    public ICommand Stop { get; }

    /// <summary>「入れる（約 396 MB）」（AI のモデルがないとき。ほかは空）。</summary>
    [ObservableProperty]
    public partial string FixLabel { get; set; } = "";

    [ObservableProperty]
    public partial ICommand? FixAction { get; set; }

    /// <summary>この基準では分けられないものがあるとき。</summary>
    [ObservableProperty]
    public partial string Outside { get; set; } = "";

    public ObservableCollection<SetupShareRow> Shares { get; } = [];

    /// <summary>まだ読んでいないもの。</summary>
    internal IReadOnlyList<BundleItem> Unread { get; set; } = [];

    internal IReadOnlyList<KeyValuePair<MediaKind, int>> UnreadKinds { get; set; } = [];

    internal string UnreadText { get; set; } = "";

    /// <summary>読み始めたときの、まだ読んでいないものの数。</summary>
    internal int FirstUnread { get; set; }
}

/// <summary>分かれたもの 1 つ（「R18　本 3,000 冊」）。</summary>
public sealed partial class SetupShareRow(string part, Func<SetupShareRow, IReadOnlyList<SetupWay>> ways, Action<SetupShareRow> look) : ObservableObject, ISetupChoice
{
    internal string Part { get; } = part;

    [ObservableProperty]
    public partial string Label { get; set; } = "";

    [ObservableProperty]
    public partial string Count { get; set; } = "";

    /// <summary>中のファイルの名前。</summary>
    [ObservableProperty]
    public partial string Files { get; set; } = "";

    [ObservableProperty]
    public partial IReadOnlyList<WorkRow> Covers { get; set; } = [];

    /// <summary>「エロ同人誌へ」「同人誌のまま」。</summary>
    [ObservableProperty]
    public partial string Chosen { get; set; } = "";

    /// <summary>別の種類へ入れる。</summary>
    [ObservableProperty]
    public partial bool IsMoved { get; set; }

    internal IReadOnlyList<BundleItem> Items { get; set; } = [];

    /// <summary>入れ先の選択肢。</summary>
    public IReadOnlyList<SetupWay> Ways => ways(this);

    /// <summary>中を見る（1 つずつ直せる）。</summary>
    public ICommand Look => field ??= new RelayCommand(() => look(this));
}

/// <summary>作品 1 つの分かれ方を直す札。</summary>
public sealed partial class SetupFix(Func<IReadOnlyList<SetupWay>> ways) : ObservableObject, ISetupChoice
{
    [ObservableProperty]
    public partial string Label { get; set; } = "";

    /// <summary>自分で直した。</summary>
    [ObservableProperty]
    public partial bool IsOwn { get; set; }

    public IReadOnlyList<SetupWay> Ways => ways();
}
