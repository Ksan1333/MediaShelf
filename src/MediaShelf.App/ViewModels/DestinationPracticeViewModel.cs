using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace MediaShelf.App.ViewModels;

/// <summary>練習の入れる先（メディアの名前・フォルダー）。</summary>
public sealed record DestinationPracticePreset(string Name, string Folder)
{
    public string Label => $"{Name}: {System.IO.Path.GetFileName(Folder)}";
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

/// <summary>
/// ガイド「受信箱」の 2 つ目の練習（v0.45.0 の整理の練習を v0.79.0 で作り直した。2026-11-06 ユーザー決定: 移動の計画をやめ、入れる先ですぐ移す）。
/// 受信箱の作品を選んで「入れる先」を押すとすぐ移る。移動先に同じ名前があれば移さない（上書きしない）ので、その作品はごみ箱へ移す。
/// ファイルには触れない（メモリの中だけ）。
/// </summary>
public sealed partial class DestinationPracticeViewModel : ObservableObject
{
    /// <summary>入れる先にすでにある名前（「上書きしません」と止める見本）。</summary>
    public const string Conflict = "架空の旅行記.mp4";

    public DestinationPracticeViewModel() => Reset();

    public IReadOnlyList<DestinationPracticePreset> Presets { get; } =
    [
        new("動画", @"20_anime"),
        new("ドキュメント", @"30_manga"),
        new("動画", @"70_youtube"),
    ];

    [ObservableProperty]
    public partial IReadOnlyList<DestinationPracticeItem> Items { get; private set; } = [];

    [ObservableProperty]
    public partial DestinationPracticeItem? SelectedItem { get; set; }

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

    private bool _stopped;

    /// <summary>入れる先を押す: 選んでいる作品をすぐ移す（同じ名前があれば移さない）。</summary>
    [RelayCommand]
    private void Move(DestinationPracticePreset? preset)
    {
        var item = SelectedItem ?? Inbox.FirstOrDefault();
        if (preset is null || item is null || item.IsMoved || item.IsTrashed)
        {
            Say("受信箱の作品を選んでから、入れる先を押します。", isError: true);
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
        SelectedItem = Inbox.FirstOrDefault();
        Update($"「{item.Name}」を「{preset.Label}」へすぐ移しました。受信箱から消えて、次の作品が選ばれます。");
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
            new("架空のまんが 第3巻.zip", "ドキュメント"),
            new(Conflict, "動画"),
        ];
        _stopped = false;
        SelectedItem = Items[0];
        Update("受信箱の作品を選んで、入れる先を押してください。");
    }

    private void Update(string message)
    {
        var conflict = Items.First(i => i.Name == Conflict);
        var steps = new (string Title, string Hint, bool Done)[]
        {
            ("2 件を入れる先へ移す", "作品を選んで、下の入れる先を押します。アニメは「動画: 20_anime」、まんがは「ドキュメント: 30_manga」へ。", Items.Count(i => i.IsMoved) >= 2),
            ("同じ名前がある作品を確かめる", "「架空の旅行記」を「動画: 70_youtube」へ入れてみます。同じ名前があるので、上書きせずに止まります。", _stopped || conflict.IsTrashed),
            ("いらない作品をごみ箱へ", "「架空の旅行記」を選んで「ごみ箱へ」（Delete キーでも）。確認なしで移り、ごみ箱から戻せます。", conflict.IsTrashed),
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
