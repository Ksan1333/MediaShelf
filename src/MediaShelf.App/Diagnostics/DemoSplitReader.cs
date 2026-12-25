using System.Globalization;
using System.IO;
using MediaShelf.App.Services;
using MediaShelf.Core.Bundles;
using MediaShelf.Core.Catalog;
using MediaShelf.Core.Model;

namespace MediaShelf.App.Diagnostics;

/// <summary>「さらに分ける」の見本。作品は読まず、名前から決めた架空の結果を返す。</summary>
internal sealed class DemoSplitReader : ISplitReader
{
    public event Action? Changed;

    /// <summary>読んでいる途中の画面を出す（出している間は終わらない）。</summary>
    public bool IsReading { get; set; }

    public SplitProgress? Progress => IsReading ? new(45, 100, 1500, null) : null;

    public string? Trait(WorkSummary work, Trait trait)
    {
        var seed = work.SourcePath.Aggregate(17 + (int)trait, (h, c) => unchecked(h * 31 + c)) & 0x7FFFFFFF;
        var isBook = work.Kind == MediaKind.Manga;
        return trait switch
        {
            Core.Bundles.Trait.Age when isBook && seed % 5 == 0 => null, // まだ見ていないもの
            Core.Bundles.Trait.Age => new[] { AgeRating.General, AgeRating.General, AgeRating.R15 }[seed % 3].ToString(),
            Core.Bundles.Trait.Pages => (work.Title.StartsWith("架空の長い本", StringComparison.Ordinal) ? 188 : 20 + seed % 40).ToString(CultureInfo.InvariantCulture),
            Core.Bundles.Trait.Photo => work.SourcePath.StartsWith(@"D:\", StringComparison.Ordinal) ? SplitParts.Photo : SplitParts.Drawing,
            Core.Bundles.Trait.Subject => SplitParts.Subjects[seed % SplitParts.Subjects.Count].Key,
            Core.Bundles.Trait.Size => seed % 3 == 0 ? "1080x1920" : "3840x2160",
            Core.Bundles.Trait.Color => isBook ? SplitParts.Mono : SplitParts.Color,
            Core.Bundles.Trait.Language => SplitParts.Japanese,
            _ => SplitParts.No,
        };
    }

    public SeenState Seen(WorkSummary work) => (SeenState)(Path.GetFileName(work.SourcePath).Length % 3);

    public bool Offers(SplitBy by) => true;

    public Task LoadAsync(IReadOnlyList<WorkSummary> works) => Task.CompletedTask;

    public Task FillAsync(Trait trait, IReadOnlyList<WorkSummary> works) => Task.CompletedTask;

    public SplitBlock? BlockOf(Trait trait) => null;

    public double SecondsOf(Trait trait, MediaKind kind) => 170;

    public async Task<bool> ReadAsync(IReadOnlyCollection<(WorkSummary Work, Trait Trait)> due)
    {
        IsReading = true;
        Changed?.Invoke();
        await Task.Delay(Timeout.Infinite);
        return true;
    }

    public void Drop(IReadOnlyCollection<(WorkSummary Work, Trait Trait)> due)
    {
    }

    public void Stop() => IsReading = false;
}
