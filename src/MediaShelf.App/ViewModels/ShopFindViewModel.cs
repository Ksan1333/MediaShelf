using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using MediaShelf.App.Collect;
using MediaShelf.Collecting;

namespace MediaShelf.App.ViewModels;

/// <summary>「店を探す」の候補の 1 つ。</summary>
/// <param name="Taken">もう登録してあるときの説明（「登録済み」「「架空の人」に登録済み」）。なければ null で、選べる。</param>
public sealed partial class ShopFindChoice(ShopCircle circle, string? taken) : ObservableObject
{
    public ShopCircle Circle { get; } = circle;
    public string Name => Circle.Name.Length > 0 ? Circle.Name : Circle.Url;
    public bool CanPick => taken is null;
    public string Note => string.Join("・", new[] { taken, Circle.IsSameName ? "名前が同じ" : null, $"「{Circle.Sample}」など {Circle.Count:N0} 件" }.OfType<string>());

    [ObservableProperty]
    public partial bool IsPicked { get; set; }
}

/// <summary>「店を探す」の 1 つの店。</summary>
public sealed partial class ShopFindGroup(string shop) : ObservableObject
{
    public string Shop { get; } = shop;
    public string Name => Shops.NameOf(Shop);
    public ObservableCollection<ShopFindChoice> Choices { get; } = [];

    /// <summary>候補の代わりに出す文（候補があれば空）。</summary>
    [ObservableProperty]
    public partial string Status { get; set; } = "";
}

/// <summary>
/// 作者の「店を探す」（2026-12-23 ユーザー決定「候補を出して選ぶ」）。名前で各店のサークルを探して並べ、選んだものだけを登録する。
/// 同じ名前の別のサークルを拾わないよう、はじめから選んではおかない。
/// </summary>
public sealed partial class ShopFindViewModel : ObservableObject
{
    /// <summary>1 つの店に並べる数（名前が同じもの、品の多いものの順）。</summary>
    internal const int Limit = 5;

    private readonly Func<IReadOnlyList<string>, bool, Action<ShopSearch>, CancellationToken, Task> _search;
    private readonly Func<ShopCircle, string?> _taken;
    private readonly Action<string> _open;
    private readonly Action<bool> _adultChanged;
    private CancellationTokenSource _stop = new();

    /// <param name="taken">もう登録してあるサークルの説明（なければ null）。</param>
    /// <param name="open">ページを開く。</param>
    public ShopFindViewModel(string author, IReadOnlyList<string> names, bool adult, Func<IReadOnlyList<string>, bool, Action<ShopSearch>, CancellationToken, Task> search, Func<ShopCircle, string?> taken,
        Action<string> open, Action<bool> adultChanged)
    {
        (_search, _taken, _open, _adultChanged) = (search, taken, open, adultChanged);
        Heading = $"「{author}」の店を探す";
        Name = string.Join("、", names);
        Adult = adult;
        Groups = [.. Shops.All.Select(s => new ShopFindGroup(s))];
        _ready = true;
    }

    private readonly bool _ready;

    public string Heading { get; }
    public IReadOnlyList<ShopFindGroup> Groups { get; }

    /// <summary>探す名前（はじめは作者名・サークル名・別名義。「、」で区切る）。</summary>
    [ObservableProperty]
    public partial string Name { get; set; }

    /// <summary>R-18 の店・品も見る（設定と同じもの）。</summary>
    [ObservableProperty]
    public partial bool Adult { get; set; }

    partial void OnAdultChanged(bool value)
    {
        if (!_ready)
            return;
        _adultChanged(value);
        SearchCommand.Execute(null);
    }

    public IReadOnlyList<ShopCircle> Picked => [.. Groups.SelectMany(g => g.Choices).Where(c => c.IsPicked && c.CanPick).Select(c => c.Circle)];
    public bool HasPicked => Picked.Count > 0;
    public string RegisterText => HasPicked ? $"{Picked.Count:N0} つの店を登録" : "選んだ店を登録";

    /// <summary>探し終えるまで（テスト用）。</summary>
    internal Task Searching { get; private set; } = Task.CompletedTask;

    [RelayCommand]
    private void Search()
    {
        Stop();
        _stop = new();
        Searching = SearchAsync(Store.SplitNames(Name), _stop.Token);
    }

    private async Task SearchAsync(IReadOnlyList<string> names, CancellationToken ct)
    {
        foreach (var group in Groups)
        {
            group.Choices.Clear();
            group.Status = names.Count == 0 ? "探す名前を入れてください" : "探しています…";
        }
        RaisePicked();
        if (names.Count == 0)
            return;
        try
        {
            await _search(names, Adult, found =>
            {
                if (ct.IsCancellationRequested || Groups.FirstOrDefault(g => g.Shop == found.Shop) is not { } group)
                    return;
                foreach (var circle in found.Circles.Take(Limit))
                {
                    var choice = new ShopFindChoice(circle, _taken(circle));
                    choice.PropertyChanged += (_, _) => RaisePicked();
                    group.Choices.Add(choice);
                }
                group.Status = group.Choices.Count > 0 ? "" : found.Failed ? "店のページを読めませんでした。時間をおいて探し直してください" : "見つかりませんでした";
            }, ct);
        }
        catch (OperationCanceledException)
        {
            // 探し直した・閉じた
        }
    }

    private void RaisePicked()
    {
        OnPropertyChanged(nameof(HasPicked));
        OnPropertyChanged(nameof(RegisterText));
    }

    [RelayCommand]
    private void OpenPage(ShopFindChoice? choice)
    {
        if (choice is not null)
            _open(choice.Circle.Url);
    }

    /// <summary>閉じた（探している途中ならやめる）。</summary>
    public void Stop() => _stop.Cancel();
}
