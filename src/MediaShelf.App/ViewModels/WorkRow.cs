using System.Globalization;
using MediaShelf.App.Services;
using MediaShelf.Core.Catalog;
using MediaShelf.Core.Model;

namespace MediaShelf.App.ViewModels;

/// <summary>一覧の 1 行。表示用の文字列をまとめる。</summary>
public sealed class WorkRow(WorkSummary work, string rootName, RootState rootState)
{
    public WorkSummary Work { get; } = work;
    public string Title => Work.Title;
    public string KindLabel => KindLabels.For(Work.Kind);
    public string UnitLabel => Work.Unit == WorkUnit.Folder ? "フォルダー" : "ファイル";
    public string RootName { get; } = rootName;
    public string SizeText => FormatSize(Work.SizeBytes);
    public string Reason => Work.Reason ?? "";

    public string StateLabel => rootState switch
    {
        RootState.Offline => "オフライン",
        RootState.Missing => "ルートなし",
        _ when Work.Availability == Availability.Missing => "見つからない",
        _ when Work.NeedsReview => "要確認",
        _ => "",
    };

    private static string FormatSize(long bytes)
    {
        string[] units = ["B", "KB", "MB", "GB", "TB"];
        double value = bytes;
        var unit = 0;
        while (value >= 1024 && unit < units.Length - 1)
        {
            value /= 1024;
            unit++;
        }
        return unit == 0 ? $"{bytes} B" : value.ToString("0.0", CultureInfo.InvariantCulture) + " " + units[unit];
    }
}

public static class KindLabels
{
    public static string For(MediaKind kind) => kind switch
    {
        MediaKind.Video => "動画",
        MediaKind.Audio => "音声",
        MediaKind.Manga => "マンガ",
        MediaKind.Game => "ゲーム",
        MediaKind.Image => "画像",
        MediaKind.Photo => "写真",
        _ => "混在",
    };
}
