using System.Globalization;
using System.Windows.Media;
using CommunityToolkit.Mvvm.ComponentModel;
using MediaShelf.App.Services;
using MediaShelf.Core.Catalog;
using MediaShelf.Core.Model;

namespace MediaShelf.App.ViewModels;

/// <summary>一覧の 1 項目。サムネイルは初めて表示されたとき（Thumbnail を読まれたとき）に読み込みを依頼する。</summary>
public sealed partial class WorkRow(WorkSummary work, string rootName, RootState rootState, Action<WorkRow>? requestThumbnail = null)
    : ObservableObject
{
    private ImageSource? _thumbnail;
    private bool _thumbnailRequested;

    public WorkSummary Work { get; } = work;
    public string Title => Work.Title;
    public MediaKind Kind => Work.Kind;
    public string KindLabel => KindLabels.For(Work.Kind);
    public string UnitLabel => Work.Unit == WorkUnit.Folder ? "フォルダー" : "ファイル";
    public string RootName { get; } = rootName;
    public string SizeText => FormatSize(Work.SizeBytes);
    public string Reason => Work.Reason ?? "";
    public string Subtitle => $"{UnitLabel} · {SizeText}";
    public bool IsIconThumbnail => Work.ThumbnailMode == ThumbnailMode.Icon;

    /// <summary>リスト表示のグループ見出し（グループ化していなければ空）。</summary>
    public string GroupLabel { get; set; } = "";

    public string StateLabel => rootState switch
    {
        RootState.Offline => "オフライン",
        RootState.Missing => "ルートなし",
        _ when Work.Availability == Availability.Missing => "見つからない",
        _ when Work.NeedsReview => "要確認",
        _ => "",
    };

    public bool HasState => StateLabel.Length > 0;

    public ImageSource? Thumbnail
    {
        get
        {
            if (_thumbnail is null && !_thumbnailRequested && requestThumbnail is not null)
            {
                _thumbnailRequested = true;
                requestThumbnail(this);
            }
            return _thumbnail;
        }
    }

    public bool HasThumbnail => _thumbnail is not null;

    [ObservableProperty]
    public partial bool IsSelected { get; set; }

    /// <summary>読み込み結果を設定する（null は「サムネイルなし」で、再依頼しない）。</summary>
    public void SetThumbnail(ImageSource? image)
    {
        _thumbnailRequested = true;
        _thumbnail = image;
        OnPropertyChanged(nameof(Thumbnail));
        OnPropertyChanged(nameof(HasThumbnail));
    }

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

/// <summary>カード表示の 1 行（仮想化のため、行単位で並べる）。</summary>
public abstract record GalleryRow;

public sealed record CardRow(IReadOnlyList<WorkRow> Items) : GalleryRow;

/// <summary>グループの見出し行。Kind は種類でまとめたときだけ設定する（色の点に使う）。</summary>
public sealed record GroupHeaderRow(string Label, int Count, bool IsCollapsed, MediaKind? Kind) : GalleryRow
{
    public string CountText => $"{Count:N0}";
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
