using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace MediaShelf.App.ViewModels;

/// <summary>練習の移動先プリセット（番号・名前・移動先）。</summary>
public sealed record PlanPracticePreset(int Key, string Name, string Folder);

/// <summary>練習の作品（受信箱にある架空の作品）。</summary>
public sealed partial class PlanPracticeItem(string name, string kind) : ObservableObject
{
    public string Name { get; } = name;
    public string Kind { get; } = kind;

    /// <summary>積んだ移動先（積んでいなければ null）。</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsPlanned), nameof(ToText), nameof(HasError), nameof(StateText))]
    public partial PlanPracticePreset? Preset { get; set; }

    /// <summary>プレビューで見つかった問題（なければ null）。</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasError), nameof(StateText))]
    public partial string? Error { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(StateText))]
    public partial bool IsMoved { get; set; }

    public bool IsPlanned => Preset is not null;
    public bool HasError => Error is not null;
    public string ToText => Preset is null ? "" : $"{Preset.Folder}\\{Name}";
    public string StateText => IsMoved ? "✓ 移しました" : Error is { } error ? $"⚠ {error}" : IsPlanned ? "移せます" : "";
}

/// <summary>
/// ガイド 6 章「整理の画面」の練習（v0.45.0。2026-10-30 ユーザー指摘: 6 章がわかりにくい）。
/// 受信箱の作品に番号（移動先プリセット）を付けて計画に積み、プレビューで止められたものを外し、実行する流れを、架空のデータで試す。
/// ファイルには触れない（メモリの中だけ）。
/// </summary>
public sealed partial class PlanPracticeViewModel : ObservableObject
{
    /// <summary>移動先にすでにある名前（プレビューで「上書きしません」と止める見本）。</summary>
    public const string Conflict = "架空の旅行記.mp4";

    public PlanPracticeViewModel() => Reset();

    public IReadOnlyList<PlanPracticePreset> Presets { get; } =
    [
        new(1, "アニメ", @"20_anime\架空アニメ"),
        new(2, "マンガ（作者ごと）", @"30_manga\架空作者 (架空サークル)"),
        new(3, "その他", "90_other"),
    ];

    [ObservableProperty]
    public partial IReadOnlyList<PlanPracticeItem> Items { get; private set; } = [];

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(PlanCommand))]
    public partial PlanPracticeItem? SelectedItem { get; set; }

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

    /// <summary>受信箱に残っている（まだ積んでいない・移していない）作品。</summary>
    public IReadOnlyList<PlanPracticeItem> Inbox => Items.Where(i => !i.IsPlanned && !i.IsMoved).ToList();

    /// <summary>計画に積んだ作品（プレビュー）。</summary>
    public IReadOnlyList<PlanPracticeItem> Planned => Items.Where(i => i.IsPlanned && !i.IsMoved).ToList();

    /// <summary>移した作品。</summary>
    public IReadOnlyList<PlanPracticeItem> Moved => Items.Where(i => i.IsMoved).ToList();

    private bool _removedConflict;

    /// <summary>番号（1〜3）で、選んでいる作品を計画に積む（受信箱で番号のキーを押すのと同じ）。</summary>
    [RelayCommand]
    private void Plan(object? key)
    {
        var item = SelectedItem ?? Inbox.FirstOrDefault();
        if (item is null || item.IsPlanned || item.IsMoved)
        {
            Say("受信箱の作品を選んでから、番号を押します。", isError: true);
            return;
        }
        var number = key switch { int i => i, string s when int.TryParse(s, out var i) => i, _ => 0 };
        if (Presets.FirstOrDefault(p => p.Key == number) is not { } preset)
            return;
        item.Preset = preset;
        // プレビュー: 移動先に同じ名前があれば止める（上書きしない）
        item.Error = item.Name == Conflict ? "移動先に同じ名前の「架空の旅行記.mp4」があります（上書きしません）" : null;
        SelectedItem = Inbox.FirstOrDefault();
        Update(item.Error is null
            ? $"「{item.Name}」を「{preset.Key} {preset.Name}」の計画に積みました。まだファイルは動いていません。"
            : $"「{item.Name}」を積みました。プレビューで止められています: {item.Error}");
    }

    /// <summary>計画から外す（受信箱に戻る）。</summary>
    [RelayCommand]
    private void Remove(PlanPracticeItem? item)
    {
        if (item is null || !item.IsPlanned || item.IsMoved)
            return;
        if (item.HasError)
            _removedConflict = true;
        item.Preset = null;
        item.Error = null;
        Update($"「{item.Name}」を計画から外し、受信箱に戻しました。");
    }

    /// <summary>計画を実行: 問題のない作品だけを移す（問題のあるものは残す）。</summary>
    [RelayCommand]
    private void Execute()
    {
        var ready = Planned.Where(i => !i.HasError).ToList();
        if (ready.Count == 0)
        {
            Say("移せる作品が計画にありません。", isError: true);
            return;
        }
        foreach (var item in ready)
            item.IsMoved = true;
        var left = Planned.Count;
        Update(left == 0 ? $"{ready.Count} 件を移しました。" : $"{ready.Count} 件を移しました。問題のある {left} 件は計画に残しました（移していません）。");
    }

    [RelayCommand]
    private void Reset()
    {
        Items =
        [
            new("架空アニメ - 03.mkv", "動画"),
            new("架空のまんが 第3巻.zip", "マンガ"),
            new(Conflict, "動画"),
        ];
        _removedConflict = false;
        SelectedItem = Items[0];
        Update("受信箱の作品を選んで、移動先の番号（1〜3）を押してください。");
    }

    private void Update(string message)
    {
        var steps = new (string Title, string Hint, bool Done)[]
        {
            ("3 件を計画に積む", "作品を選んで 1・2・3 を押します（下の番号のボタンでも）。「架空の旅行記」は 3 その他へ。", Items.All(i => i.IsPlanned || i.IsMoved) || _removedConflict),
            ("止められた作品を計画から外す", "プレビューで ⚠ の出た行の「外す」を押します。移動先に同じ名前があるので、上書きしないよう止まっています。", _removedConflict),
            ("計画を実行して移す", "「計画を実行」を押します。問題のない作品だけが移ります。", Moved.Count >= 2),
        };
        var current = Array.FindIndex(steps, s => !s.Done);
        Steps = steps.Select((s, i) => new PracticeStep(i + 1, s.Title, s.Hint, s.Done, i == current)).ToList();
        ProgressText = $"{steps.Count(s => s.Done)} / {steps.Length}";
        IsComplete = current < 0;
        OnPropertyChanged(nameof(Inbox));
        OnPropertyChanged(nameof(Planned));
        OnPropertyChanged(nameof(Moved));
        Say(message + (IsComplete ? "　✓ すべてできました" : ""));
    }

    private void Say(string text, bool isError = false)
    {
        Message = text;
        MessageIsError = isError;
    }
}

/// <summary>練習の課題の 1 段（整理・開くの練習で使う）。</summary>
public sealed record PracticeStep(int Number, string Title, string Hint, bool IsDone, bool IsCurrent);
