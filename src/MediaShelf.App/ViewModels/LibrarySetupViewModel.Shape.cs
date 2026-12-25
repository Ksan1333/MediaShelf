using MediaShelf.Core.Bundles;

namespace MediaShelf.App.ViewModels;

// ---- カードのそろえ方（2026-12-25 ユーザー「4つとも全部いれよう」）。大きいカードを分け、少ない月と同じ人をまとめる。分け方は BundleShaper ----
public sealed partial class LibrarySetupViewModel
{
    private const string OwnBadge = "自分で選びました";

    private SetupSwitch SizeSwitch => field ??= new("中身の数をそろえる", () => Chose(_choices with { EvensSizes = !_choices.EvensSizes }, _looking));

    private SetupSwitch PeopleSwitch => field ??= new("同じ人を 1 枚にまとめる", () => Chose(_choices with { JoinsPeople = !_choices.JoinsPeople }, _looking));

    private SetupShapeRow ShapeRow => field ??= new([SizeSwitch, PeopleSwitch]);

    /// <summary>左のいちばん上の札。</summary>
    private IReadOnlyList<SetupPartRow> ShapeRows()
    {
        if (_plan is not { Bundles.Count: > 0 } plan)
            return [];
        var (most, split) = (new BundleShape().Most, plan.Large.Where(l => l.Cards > 1).ToList());
        (SizeSwitch.IsOn, SizeSwitch.Note) = (_choices.EvensSizes, !_choices.EvensSizes ? "多いカードも分けず、数件しかない月もまとめません。"
            : (split.Count > 0 ? $"{most:N0} 件より多い {split.Count:N0} 枚を、年や月で {split.Sum(l => l.Cards):N0} 枚に分けました。" : $"{most:N0} 件より多いカードがあれば、年や月で分けます。") + "数件しかない月は、年に 1 枚にまとめます。");
        (PeopleSwitch.IsOn, PeopleSwitch.IsShown, PeopleSwitch.Note) = (_choices.JoinsPeople, plan.Shared.Count > 0, _choices.JoinsPeople
            ? $"別々のフォルダーにあった {plan.Shared.Count(s => s.IsJoined):N0} 人を、1 人 1 枚にまとめました。" : "同じ人でも、フォルダーごとに別のカードにします。");
        return [ShapeRow];
    }

    private IReadOnlyList<SetupPartRow> LargeRows()
    {
        var large = _plan?.Large ?? [];
        _large.Text = $"{new BundleShape().Most:N0} 件より多いカード {large.Count:N0} 枚の分け方";
        return large.Count == 0 ? [] : _large.IsOpen ? [_large, .. large.Select(RowOf)] : [_large];
    }

    private IReadOnlyList<SetupPartRow> SharedRows()
    {
        var shared = _choices.JoinsPeople ? _plan?.Shared ?? [] : [];
        _shared.Text = $"フォルダーが 2 つ以上ある人 {shared.Count:N0} 人";
        return shared.Count == 0 ? [] : _shared.IsOpen ? [_shared, .. shared.Select(RowOf)] : [_shared];
    }

    private static Looking LookOf(LargeBundle large)
    {
        var key = large.Whole.Key;
        return new("large:" + key, large.Whole.Title, b => (b.Whole ?? b.Key) == key);
    }

    private static Looking LookOf(SharedPerson person)
    {
        var key = person.Key;
        return new("person:" + key, person.Name, b => b.Person is { } name && NameRules.PersonKey(name) == key);
    }

    private SetupQuestionRow RowOf(LargeBundle large)
    {
        var whole = large.Whole;
        var row = RowFor(LookOf(large), whole.Places.Count > 1 ? whole.Title : whole.Origin == BundleOrigin.Folder ? PlaceOf(whole.Place) : $"{PlaceOf(whole.Place)} › {whole.Title}");
        (row.Badge, row.Count) = (large.Span is null ? "" : OwnBadge, $"カード {large.Cards:N0} 枚");
        row.Note = $"{SetupCard.CountOf(whole.Items)}。" + (large.Span is not null ? "" : large.Cards > 1 ? $"おまかせでは、年や月で {large.Cards:N0} 枚に分けました。" : "おまかせでは、分けずに 1 枚にしました。");
        row.Ways = [Way(AutoLabel, large.Span is null, () => Choose(null)), Way("年ごと", large.Span == BundleSpan.Years, () => Choose(BundleSpan.Years)),
            Way("月ごと", large.Span == BundleSpan.Months, () => Choose(BundleSpan.Months)), Way("1 枚のまま", large.Span == BundleSpan.Whole, () => Choose(BundleSpan.Whole))];
        return row;

        void Choose(BundleSpan? span)
        {
            var spans = new Dictionary<string, BundleSpan>(_choices.Spans);
            if (span is { } chosen)
                spans[whole.Key] = chosen;
            else
                spans.Remove(whole.Key);
            Chose(_choices with { Spans = spans }, LookOf(large));
        }
    }

    private SetupQuestionRow RowOf(SharedPerson person)
    {
        var look = LookOf(person);
        var row = RowFor(look, person.Name);
        (row.Badge, row.Count) = (person.IsJoined ? "" : OwnBadge, $"カード {_plan!.Bundles.Count(look.Holds):N0} 枚");
        row.Note = $"{string.Join("と", person.Places.Take(2).Select(p => $"「{PlaceOf(p)}」"))}{(person.Places.Count > 2 ? "など" : "の")} {person.Places.Count:N0} か所に、作品が {person.Items:N0} 件あります。";
        row.Ways = [Way("1 枚にまとめる", person.IsJoined, () => Chose(_choices with { Apart = [.. _choices.Apart.Where(k => k != person.Key)] }, look)),
            Way("別々のまま", !person.IsJoined, () => Chose(_choices with { Apart = [.. _choices.Apart.Union([person.Key])] }, look))];
        return row;
    }
}
