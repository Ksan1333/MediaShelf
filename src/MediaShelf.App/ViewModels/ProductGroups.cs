using MediaShelf.Core.Catalog;

namespace MediaShelf.App.ViewModels;

/// <summary>品番のある作品を、品番の頭（英字。メーカーやシリーズごとに決まっている）で分ける（docs/design/features/av-info.md）。</summary>
internal static class ProductGroups
{
    public const string Rest = "ほかの品番", None = "品番なし";

    private const string Mark = "product:";

    /// <summary>作品の品番（「ABC-123」。なければ null）。2 つ以上あれば、先のもの。</summary>
    public static string? CodeOf(WorkSummary work) =>
        work.Facts.FirstOrDefault(f => f.Field == NameFields.ExternalId && f.Value.StartsWith(Mark, StringComparison.Ordinal))?.Value[Mark.Length..];

    private static string? HeadOf(WorkSummary work) => CodeOf(work) is { } code && code.IndexOf('-') is > 0 and var at ? code[..at] : null;

    /// <summary>2 本以上ある頭の見出し。</summary>
    public static IReadOnlyDictionary<string, string> LabelsOf(IEnumerable<WorkSummary> works) =>
        works.GroupBy(HeadOf).Where(g => g.Key is not null && g.Skip(1).Any()).ToDictionary(g => g.Key!, g => MakerOf(g) is { } maker ? $"{g.Key}　{maker}" : g.Key!, StringComparer.Ordinal);

    public static string LabelOf(WorkSummary work, IReadOnlyDictionary<string, string> labels) => HeadOf(work) is not { } head ? None : labels.GetValueOrDefault(head, Rest);

    /// <summary>その頭の作品に付いたメーカー（いちばん多いもの）。</summary>
    private static string? MakerOf(IEnumerable<WorkSummary> works) =>
        works.SelectMany(w => w.Tags).Where(t => t.StartsWith(MakerTag, StringComparison.Ordinal)).GroupBy(t => t).OrderByDescending(g => g.Count()).ThenBy(g => g.Key, StringComparer.Ordinal).FirstOrDefault()?.Key[MakerTag.Length..];

    public const string MakerTag = "メーカー:";
}
