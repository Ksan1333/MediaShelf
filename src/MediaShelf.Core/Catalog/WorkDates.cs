using System.Globalization;
using MediaShelf.Core.Model;

namespace MediaShelf.Core.Catalog;

/// <summary>作品の日付：名前から読んだ日付（投稿日・発行日・撮影日時）、なければ名前の頭の日付、それもなければ更新日。</summary>
public static class WorkDates
{
    public static DateOnly Of(WorkSummary work) =>
        Parse(work.FirstFact(NameFields.Date)) ?? Parse(work.FirstFact(NameFields.ShotAt)) ?? Parse(FolderFormats.DateOf(Path.GetFileName(work.SourcePath)))
        ?? DateOnly.FromDateTime((work.ModifiedAt ?? work.CreatedAt).ToLocalTime());

    /// <summary>「2024-07-12」「2024-07」「2024-07-12T10:00:00」。月までしか分からなければ 1 日にする。</summary>
    private static DateOnly? Parse(string? text) =>
        text is null ? null
        : DateOnly.TryParseExact(text.Split('T')[0], ["yyyy-MM-dd", "yyyy-MM"], CultureInfo.InvariantCulture, DateTimeStyles.None, out var day) ? day : null;
}
