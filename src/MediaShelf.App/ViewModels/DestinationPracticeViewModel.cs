using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace MediaShelf.App.ViewModels;

/// <summary>練習の入れる先（メディアの名前・フォルダー。中のフォルダーは「20_anime\架空の監督」）。</summary>
public sealed record DestinationPracticePreset(string Name, string Folder)
{
    /// <summary>「動画: 20_anime › 架空の監督」（受信箱の帯の書き方と同じ）。</summary>
    public string Label => $"{Name}: {Folder.Replace("\\", " › ")}";

    /// <summary>メニューに出す名前（いちばん下のフォルダーの名前）。</summary>
    public string Leaf => System.IO.Path.GetFileName(Folder);

    public bool IsTop => !Folder.Contains('\\');
}

/// <summary>練習のメディアのまとまり（帯の「動画 ▾」）。先頭がメディアのフォルダー、続けてその中のフォルダー。</summary>
public sealed record DestinationPracticeGroup(string Name, IReadOnlyList<DestinationPracticePreset> Folders)
{
    public string Header => Name + " ▾";

    /// <summary>メディアのフォルダー（メニューの 1 段目）。</summary>
    public IEnumerable<DestinationPracticePreset> Tops => Folders.Where(f => f.IsTop);

    /// <summary>そのフォルダーのすぐ中のフォルダー（メニューの 2 段目）。</summary>
    public IEnumerable<DestinationPracticePreset> ChildrenOf(DestinationPracticePreset top) =>
        Folders.Where(f => !f.IsTop && f.Folder.StartsWith(top.Folder + "\\", StringComparison.Ordinal));
}

/// <summary>練習の作品（受信箱にある架空の作品）。</summary>
public sealed partial class DestinationPracticeItem(string name, string kind) : ObservableObject
{
    public string Name { get; } = name;
    public string Kind { get; } = kind;

    /// <summary>移した先（移していなければ null）。</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsMoved), nameof(ToText), nameof(StateText))]
    public partial DestinationPracticePreset? MovedTo { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(StateText))]
    public partial bool IsTrashed { get; set; }

    public bool IsMoved => MovedTo is not null;
    public string ToText => MovedTo is null ? "" : $"{MovedTo.Folder}\\{Name}";
    public string StateText => IsTrashed ? "🗑 ごみ箱へ移しました" : IsMoved ? "✓ 移しました" : "";
}

/// <summary>入れる先をどこから選んだか（課題の済みを見分ける）。</summary>
public enum DestinationPracticeSource { Menu, Recent, Found }

/// <summary>
/// ガイド「受信箱」の 2 つ目の練習（v0.45.0 の整理の練習を v0.79.0 で作り直し、v1.0.1 で v0.81.0 の帯に合わせた）。
/// 受信箱の作品を選んで、メディアの ▾・最近使った先・入れる先を探す のどれかで入れる先を押すとすぐ移る。
/// 入れる先に同じ名前があれば移さない（上書きしない）ので、その作品はごみ箱へ移す。ファイルには触れない（メモリの中だけ）。
/// </summary>
public sealed partial class DestinationPracticeViewModel : ObservableObject
{
    /// <summary>入れる先にすでにある名前（「上書きしません」と止める見本）。</summary>
    public const string Conflict = "架空の旅行記.mp4";

    public const int RecentLimit = 5;

    public DestinationPracticeViewModel() => Reset();

    public IReadOnlyList<DestinationPracticeGroup> Groups { get; } =
    [
        new("動画", [new("動画", "20_anime"), new("動画", @"20_anime\架空の監督"), new("動画", "70_youtube")]),
        new("ドキュメント", [new("ドキュメント", "30_manga"), new("ドキュメント", @"30_manga\架空作者 (架空サークル)")]),
    ];

    /// <summary>すべての入れる先（メディアのフォルダーと中のフォルダー）。</summary>
    public IReadOnlyList<DestinationPracticePreset> Presets => Groups.SelectMany(g => g.Folders).ToList();

    [ObservableProperty]
    public partial IReadOnlyList<DestinationPracticeItem> Items { get; private set; } = [];

    [ObservableProperty]
    public partial DestinationPracticeItem? SelectedItem { get; set; }

    /// <summary>最近使った先（新しい順に 5 つまで）。</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasRecents))]
    public partial IReadOnlyList<DestinationPracticePreset> Recents { get; private set; } = [];

    public bool HasRecents => Recents.Count > 0;

    /// <summary>「入れる先を探す」の言葉。</summary>
    [ObservableProperty]
    public partial string Query { get; set; } = "";

    /// <summary>見つかった先（言葉をすべて含む先。言葉がなければ空）。</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasResults), nameof(ShowNoResults))]
    public partial IReadOnlyList<DestinationPracticePreset> Results { get; private set; } = [];

    public bool HasResults => Results.Count > 0;
    public bool ShowNoResults => Results.Count == 0 && Query.Trim().Length > 0;

    [ObservableProperty]
    public partial IReadOnlyList<PracticeStep> Steps { get; private set; } = [];

    [ObservableProperty]
    public partial string Message { get; private set; } = "";

    [ObservableProperty]
    public partial bool MessageIsError { get; private set; }

    [ObservableProperty]
    public partial string ProgressText { get; private set; } = "";

    [ObservableProperty]
    public partial bool IsComplete { get; private set; }

    /// <summary>受信箱に残っている（まだ移していない・ごみ箱へ移していない）作品。</summary>
    public IReadOnlyList<DestinationPracticeItem> Inbox => Items.Where(i => !i.IsMoved && !i.IsTrashed).ToList();

    /// <summary>移した・ごみ箱へ移した作品。</summary>
    public IReadOnlyList<DestinationPracticeItem> Moved => Items.Where(i => i.IsMoved || i.IsTrashed).ToList();

    private readonly HashSet<DestinationPracticeSource> _usedSources = [];
    private bool _stopped;

    partial void OnQueryChanged(string value)
    {
        var words = value.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        Results = words.Length == 0
            ? []
            : Presets.Where(p => words.All(w => p.Label.Contains(w, StringComparison.OrdinalIgnoreCase)))
                .OrderBy(p => p.IsTop).ThenBy(p => p.Label.Length).ToList();
        OnPropertyChanged(nameof(ShowNoResults));
    }

    /// <summary>メディアの ▾ のメニューで入れる先を押す。</summary>
    [RelayCommand]
    private void Move(DestinationPracticePreset? preset) => MoveFrom(preset, DestinationPracticeSource.Menu);

    /// <summary>最近使った先を押す。</summary>
    [RelayCommand]
    private void MoveRecent(DestinationPracticePreset? preset) => MoveFrom(preset, DestinationPracticeSource.Recent);

    /// <summary>見つかった先を押す（移したら探す欄を消す）。</summary>
    [RelayCommand]
    private void MoveFound(DestinationPracticePreset? preset) => MoveFrom(preset, DestinationPracticeSource.Found);

    /// <summary>探す欄で Enter: いちばん上の見つかった先へ移す。</summary>
    [RelayCommand]
    private void MoveToFirstResult()
    {
        if (Results.Count > 0)
            MoveFrom(Results[0], DestinationPracticeSource.Found);
    }

    [RelayCommand]
    private void ClearQuery() => Query = "";

    private void MoveFrom(DestinationPracticePreset? preset, DestinationPracticeSource source)
    {
        var item = SelectedItem ?? Inbox.FirstOrDefault();
        if (preset is null || item is null || item.IsMoved || item.IsTrashed)
        {
            Say("新着の整理の作品を選んでから、入れる先を押します。", isError: true);
            return;
        }
        if (item.Name == Conflict)
        {
            _stopped = true;
            Update($"「{item.Name}」は移しませんでした: 入れる先に同じ名前の「{Conflict}」があります（上書きしません）。");
            MessageIsError = true;
            return;
        }
        item.MovedTo = preset;
        _usedSources.Add(source);
        Recents = new[] { preset }.Concat(Recents.Where(r => r != preset)).Take(RecentLimit).ToList();
        if (source == DestinationPracticeSource.Found)
            Query = "";
        SelectedItem = Inbox.FirstOrDefault();
        Update($"「{item.Name}」を「{preset.Label}」へすぐ移しました。新着の整理から消えて、次の作品が選ばれます。");
    }

    /// <summary>ごみ箱へ（確認なし。ごみ箱から戻せる）。</summary>
    [RelayCommand]
    private void Delete()
    {
        var item = SelectedItem ?? Inbox.FirstOrDefault();
        if (item is null || item.IsMoved || item.IsTrashed)
            return;
        item.IsTrashed = true;
        SelectedItem = Inbox.FirstOrDefault();
        Update($"「{item.Name}」をごみ箱へ移しました（ごみ箱から戻せます）。");
    }

    [RelayCommand]
    private void Reset()
    {
        Items =
        [
            new("架空アニメ - 03.mkv", "動画"),
            new("架空アニメ - 04.mkv", "動画"),
            new("架空のまんが 第3巻.zip", "ドキュメント"),
            new(Conflict, "動画"),
        ];
        _stopped = false;
        _usedSources.Clear();
        Recents = [];
        Query = "";
        SelectedItem = Items[0];
        Update("新着の整理の作品を選んで、入れる先を押してください。");
    }

    private void Update(string message)
    {
        var conflict = Items.First(i => i.Name == Conflict);
        var steps = new (string Title, string Hint, bool Done)[]
        {
            ("メディアの ▾ から選ぶ", "「動画 ▾」→「20_anime」→「ここに入れる」で、アニメの 3 話を移します。", _usedSources.Contains(DestinationPracticeSource.Menu)),
            ("最近使った先で 1 回で移す", "「最近使った先」に出た「動画: 20_anime」を押して、4 話も同じ先へ移します。", _usedSources.Contains(DestinationPracticeSource.Recent)),
            ("探して中のフォルダーへ", "「入れる先を探す」に「架空作者」と入れて、見つかった先（Enter でも）でまんがを移します。", _usedSources.Contains(DestinationPracticeSource.Found)),
            ("同じ名前は止まる → ごみ箱へ", "「架空の旅行記」をどこかへ入れると、同じ名前があるので上書きせずに止まります。そのあと「ごみ箱へ」（Delete キーでも）。確認なしで移り、ごみ箱から戻せます。", _stopped && conflict.IsTrashed),
        };
        var current = Array.FindIndex(steps, s => !s.Done);
        Steps = steps.Select((s, i) => new PracticeStep(i + 1, s.Title, s.Hint, s.Done, i == current)).ToList();
        ProgressText = $"{steps.Count(s => s.Done)} / {steps.Length}";
        IsComplete = current < 0;
        OnPropertyChanged(nameof(Inbox));
        OnPropertyChanged(nameof(Moved));
        Say(message + (IsComplete ? "　✓ すべてできました" : ""));
    }

    private void Say(string text, bool isError = false)
    {
        Message = text;
        MessageIsError = isError;
    }
}

/// <summary>練習の課題の 1 段（受信箱・開くの練習で使う）。</summary>
public sealed record PracticeStep(int Number, string Title, string Hint, bool IsDone, bool IsCurrent);
