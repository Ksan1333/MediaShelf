using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using MediaShelf.Core.Bundles;
using MediaShelf.Core.Catalog;

namespace MediaShelf.App.ViewModels;

// ---- 増えた分（2026-12-25 ユーザー「4つとも全部いれよう」）。同じ決まりで自動で入れ、どこに入ったかと、新しく迷った所だけを知らせる ----
public sealed partial class LibrarySetupViewModel
{
    private const string NewLabel = "新しい";

    /// <summary>「前に確かめてから、124 件増えました」（空なら帯を出さない）。</summary>
    [ObservableProperty]
    public partial string GrownText { get; private set; } = "";

    /// <summary>どこに入ったか。</summary>
    [ObservableProperty]
    public partial string GrownNote { get; private set; } = "";

    [ObservableProperty]
    public partial bool HasNewAsks { get; private set; }

    /// <summary>増えた分だけを出している。</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(NewLabelNow))]
    public partial bool OnlyNew { get; private set; }

    public string NewLabelNow => OnlyNew ? "全部に戻す" : "増えた分だけ見る";

    private bool IsNew(BundleItem item) => _choices.SeenUntil is { } seen && item.Tag is WorkSummary work && work.CreatedAt > seen;

    /// <summary>増えたものだけが入っている所。前からある所は、決めないまま進んだのかもしれないので、増えても聞き直さない。</summary>
    private bool IsNewPlace(FolderQuestion question) => question.Folder.Items.Count > 0 && question.Folder.Items.All(IsNew);

    private IEnumerable<SetupSortRow> NewNames => Names.Where(n => n.IsUnsure && _nameRows[n.Key].Folders.All(f => f.AllItems().All(IsNew)));

    private IEnumerable<FolderQuestion> NewQuestions => (_plan?.Questions ?? []).Where(q => q.IsUnsure && IsNewPlace(q));

    private string BadgeOf(Bundle whole, Bundle shown) => shown.Items.Count(IsNew) is > 0 and var count ? whole.Items.All(IsNew) ? NewLabel : $"＋{count:N0}" : "";

    /// <summary>全部を見る画面の上の帯。初めて見たときは、そこまでの分を確かめたとみなす。</summary>
    private void ShowGrowth()
    {
        if (!IsResult || _plan is not { } plan)
        {
            (GrownText, GrownNote, HasNewAsks) = ("", "", false);
            return;
        }
        if (_choices.SeenUntil is null)
            SeeAll();
        var grown = plan.Bundles.Select(b => (New: b.Items.Count(IsNew), All: b.Items.Count)).Where(b => b.New > 0).ToList();
        var asks = NewNames.Count() + NewQuestions.Count();
        var where = new[] { ("今までのカード", grown.Where(b => b.New < b.All).ToList()), ("新しいカード", grown.Where(b => b.New == b.All).ToList()) }
            .Where(w => w.Item2.Count > 0).Select(w => $"{w.Item1} {w.Item2.Count:N0} 枚に {w.Item2.Sum(b => b.New):N0} 件");
        (GrownText, HasNewAsks) = (grown.Count == 0 ? "" : $"前に確かめてから、{grown.Sum(b => b.New):N0} 件増えました", asks > 0);
        GrownNote = $"{string.Join("、", where)}を、同じ決まりで入れました。{(asks > 0 ? $"どう分けるか迷った所が {asks:N0} か所あります。" : "")}";
        if (grown.Count == 0)
            OnlyNew = false;
    }

    private void SeeAll() => Save(_choices with { SeenUntil = (_works ?? []).Select(w => w.CreatedAt).DefaultIfEmpty().Max() });

    /// <summary>増えた分だけの、種類 → まとまりの枚数と、全部の枚数。</summary>
    private (IReadOnlyDictionary<string, int> Cards, int Count) NewCards()
    {
        var kinds = (_plan?.Bundles ?? []).Select(b => b.Items.Where(IsNew).Select(KindOf).Distinct().ToList()).Where(k => k.Count > 0).ToList();
        return (kinds.SelectMany(k => k).CountBy(k => k).ToDictionary(), kinds.Count);
    }

    [RelayCommand]
    private void ToggleNew()
    {
        (OnlyNew, _inside) = (!OnlyNew, null);
        _narrowed.Clear();
        if (OnlyNew && ShownKind is { } kind && !NewCards().Cards.ContainsKey(kind))
            Save(_choices with { ShownKind = null }); // 選んでいた種類には増えていない
        ShowFilters();
        ShowCards();
    }

    [RelayCommand]
    private void ConfirmGrown()
    {
        SeeAll();
        OnlyNew = false;
        ShowGrowth();
        ShowFilters();
        ShowCards();
    }

    /// <summary>新しく迷った所の、選ぶ段へ。</summary>
    [RelayCommand]
    private void AskNew()
    {
        if (NewNames.FirstOrDefault() is { } name)
        {
            GoTo(LibrarySetupStep.Names);
            Look(name);
        }
        else if (NewQuestions.FirstOrDefault() is { } question)
        {
            GoTo(LibrarySetupStep.Check);
            LookAt(LookOf(question.Folder));
        }
    }
}
