using System.Globalization;
using System.IO;
using System.Windows.Media;
using CommunityToolkit.Mvvm.ComponentModel;
using MediaShelf.App.Services;
using MediaShelf.Core.Catalog;
using MediaShelf.Core.Model;

namespace MediaShelf.App.ViewModels;

/// <summary>カード・リストに並ぶ 1 項目（作品またはフォルダー）。リストの列と同じ名前のプロパティを持つ。</summary>
public abstract partial class GalleryItem : ObservableObject
{
    public abstract string Title { get; }
    public abstract string KindLabel { get; }
    public virtual string Author => "";
    public virtual string DateText => "";
    public abstract string SizeText { get; }
    public virtual string StateLabel => "";
    public virtual string Reason => "";
    public virtual bool IsFolder => false;

    [ObservableProperty]
    public partial bool IsSelected { get; set; }
}

/// <summary>フォルダー画面の 1 フォルダー（ルートの一覧ではルート自体）。ダブルクリックで中に入る。</summary>
public sealed class FolderItem(FolderLocation location, string name, int count, long sizeBytes) : GalleryItem
{
    public FolderLocation Location { get; } = location;
    public override string Title => name;
    public override string KindLabel => "フォルダー";
    public override bool IsFolder => true;
    public override string SizeText => WorkRow.FormatSize(sizeBytes);
    public int Count => count;
    public override string Reason => $"{count:N0} 件";
    public string Subtitle => $"{count:N0} 件 · {SizeText}";
}

/// <summary>フォルダー画面の場所。RootId が null ならルートの一覧、Path が空ならルートの一番上。</summary>
public sealed record FolderLocation(string? RootId, string Path)
{
    public static FolderLocation Top { get; } = new(null, "");

    public FolderLocation? Parent => RootId is null ? null
        : Path.Length == 0 ? Top
        : new FolderLocation(RootId, System.IO.Path.GetDirectoryName(Path) ?? "");
}

/// <summary>アドレスバー（パンくず）の 1 区切り。</summary>
public sealed record Breadcrumb(string Label, FolderLocation Location);

/// <summary>一覧の 1 作品。サムネイルは初めて表示されたとき（Thumbnail を読まれたとき）に読み込みを依頼する。</summary>
public sealed partial class WorkRow(WorkSummary work, string rootName, RootState rootState, Action<WorkRow>? requestThumbnail = null)
    : GalleryItem
{
    private ImageSource? _thumbnail;
    private bool _thumbnailRequested;

    public WorkSummary Work { get; } = work;
    public override string Title => Work.Title;
    public MediaKind Kind => Work.Kind;
    public override string KindLabel => KindLabels.For(Work.Kind);
    public string UnitLabel => Work.Unit == WorkUnit.Folder ? "フォルダー" : "ファイル";
    public string RootName { get; } = rootName;
    public override string SizeText => FormatSize(Work.SizeBytes);
    /// <summary>判定根拠と、値を読み取ったパターン（例「動画ファイル ／ P5 P8」）。</summary>
    public override string Reason
    {
        get
        {
            // P2 P8 P11 の順（ユーザー定義は後ろ）
            var patterns = Work.Facts.Select(f => f.Pattern).Where(p => p != NameFields.ManualPattern).Distinct()
                .OrderBy(p => p.StartsWith('P') && int.TryParse(p[1..], out var n) ? n : int.MaxValue)
                .ThenBy(p => p, StringComparer.Ordinal)
                .ToList();
            return (Work.Reason ?? "") + (patterns.Count > 0 ? " ／ " + string.Join(" ", patterns) : "");
        }
    }

    /// <summary>作者（なければサークル）。</summary>
    public override string Author => Work.FirstFact(NameFields.Author) ?? Work.FirstFact(NameFields.Circle) ?? "";

    /// <summary>投稿日・発行日（なければ撮影日の日付部分）。</summary>
    public override string DateText => Work.FirstFact(NameFields.Date) ?? Work.FirstFact(NameFields.ShotAt)?.Split('T')[0] ?? "";

    public string Subtitle => Author.Length > 0 ? $"{Author} · {SizeText}" : $"{UnitLabel} · {SizeText}";

    /// <summary>検索（§5.3）: タイトル・ファイル名・作者/サークル・タグ・外部 ID などの値に含まれるか。</summary>
    public bool Matches(string text) =>
        Work.Title.Contains(text, StringComparison.CurrentCultureIgnoreCase)
        || Path.GetFileName(Work.SourcePath).Contains(text, StringComparison.CurrentCultureIgnoreCase)
        || Work.Facts.Any(f => f.Value.Contains(text, StringComparison.CurrentCultureIgnoreCase));
    public bool IsIconThumbnail => Work.ThumbnailMode == ThumbnailMode.Icon;

    /// <summary>リスト表示のグループ見出し（グループ化していなければ空）。</summary>
    public string GroupLabel { get; set; } = "";

    public override string StateLabel => rootState switch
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

    /// <summary>読み込み結果を設定する（null は「サムネイルなし」で、再依頼しない）。</summary>
    public void SetThumbnail(ImageSource? image)
    {
        _thumbnailRequested = true;
        _thumbnail = image;
        OnPropertyChanged(nameof(Thumbnail));
        OnPropertyChanged(nameof(HasThumbnail));
    }

    public static string FormatSize(long bytes)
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

/// <summary>設定画面のパターン 1 つ（チェックで有効/無効を切り替える）。</summary>
public sealed partial class PatternToggle(string id, string name, string example, bool isEnabled, Action<string, bool> onChanged)
    : ObservableObject
{
    public string Id { get; } = id;
    public string Name { get; } = name;
    public string Example { get; } = example;

    [ObservableProperty]
    public partial bool IsEnabled { get; set; } = isEnabled;

    partial void OnIsEnabledChanged(bool value) => onChanged(Id, value);
}

/// <summary>カード表示の 1 行（仮想化のため、行単位で並べる）。</summary>
public abstract record GalleryRow;

public sealed record CardRow(IReadOnlyList<GalleryItem> Items) : GalleryRow;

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
