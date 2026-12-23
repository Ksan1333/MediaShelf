using System.Globalization;
using System.IO;
using System.Windows.Media;
using CommunityToolkit.Mvvm.ComponentModel;
using MediaShelf.Creating;

namespace MediaShelf.App.Create;

/// <summary>生成結果に並べる 1 件（生成した画像・参考画像・動画のどれか）。</summary>
public sealed partial class ResultItem : ObservableObject
{
    public ResultItem(KilnImage image) => Image = image;

    public ResultItem(KilnRef reference) => Ref = reference;

    public ResultItem(KilnClip clip) => Clip = clip;

    public KilnImage? Image { get; private set; }

    public KilnRef? Ref { get; private set; }

    public KilnClip? Clip { get; private set; }

    public string Key => Image is { } i ? $"i{i.Id}" : Ref is { } r ? $"r{r.Id}" : $"c{Clip!.Id}";

    public long At => Image?.CreatedAt ?? Ref?.SavedAt ?? Clip!.CreatedAt;

    public DateOnly Day => DateOnly.FromDateTime(DateTimeOffset.FromUnixTimeSeconds(At).LocalDateTime);

    public string DayKey => Day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

    public string Path => Image?.Path ?? Ref?.File ?? Clip!.Path;

    /// <summary>開くファイル（拡大後があれば、そちら）。</summary>
    public string Shown => Image?.Upscaled is { Length: > 0 } up && File.Exists(up) ? up : Path;

    /// <summary>絵を作るファイル（動画・参考画像は小さい絵があればそれ）。</summary>
    public string PictureFile => Clip?.Thumb ?? Ref?.Thumb ?? Path;

    public int Width => Image?.Width ?? Ref?.Width ?? Clip!.Width;

    public int Height => Image?.Height ?? Ref?.Height ?? Clip!.Height;

    public double Ratio => Width > 0 && Height > 0 ? (double)Width / Height : 1;

    public string Title => Image is { } i ? CreatePages.Short(i.Checkpoint) is { Length: > 0 } m ? m : "モデル不明"
        : Ref is { } r ? r.Author is { Length: > 0 } a ? a : "参考画像" : $"動画（{Clip!.Frames / (double)Math.Max(1, Clip.Fps):0.#}秒）";

    /// <summary>作ったモデル（並べ替え・グループ・リスト）。</summary>
    public string ModelName => Ref is not null ? "参考画像" : CreatePages.Short(Image?.Checkpoint ?? Clip?.Model) is { Length: > 0 } m ? m : "モデル不明";

    public string KindText => Image is not null ? "生成した画像" : Ref is not null ? "参考画像" : "動画";

    public string SizeText => Width > 0 && Height > 0 ? $"{Width}×{Height}" : "";

    public string TimeText => DateTimeOffset.FromUnixTimeSeconds(At).LocalDateTime.ToString("yyyy/MM/dd HH:mm", CultureInfo.InvariantCulture);

    public string Prompt => Image?.Positive ?? Ref?.Prompt ?? Clip!.Motion;

    public int Rating => Image?.Rating ?? Clip?.Rating ?? (Ref!.FavoriteAt is null ? 0 : 1);

    public string Stars => Ref is { FavoriteAt: not null } ? "♥" : Rating > 0 ? $"★{Rating}" : "";

    public string Badge => Image is { } i ? i.Verdict switch { "cracked" => "破綻", "bisque" => "指示不足", _ => InLibrary ? "ライブラリ" : i.Upscaled is null ? "" : "拡大済み" }
        : Ref is not null ? "参考" : Clip!.Adopted ? "採用" : "動画";

    public bool IsVideo => Clip is not null || MediaShelf.Core.Model.FileClassifier.Classify(Path) == MediaShelf.Core.Model.FileCategory.Video;

    [ObservableProperty]
    public partial ImageSource? Picture { get; set; }

    [ObservableProperty]
    public partial bool IsSelected { get; set; }

    /// <summary>並べたときの大きさ。</summary>
    [ObservableProperty]
    public partial double TileWidth { get; set; }

    [ObservableProperty]
    public partial double TileHeight { get; set; }

    /// <summary>「ライブラリに入れる」で入れたもの（読むときに画面が決める）。</summary>
    public bool InLibrary { get; set; }

    internal bool PictureAsked { get; set; }

    /// <summary>記録を読み直したとき、絵と選択を残したまま中身だけ替える。</summary>
    public void Take(ResultItem next)
    {
        if (PictureFile != next.PictureFile)
            (Picture, PictureAsked) = (null, false);
        (Image, Ref, Clip, InLibrary) = (next.Image, next.Ref, next.Clip, next.InLibrary);
        OnPropertyChanged((string?)null);
    }

    public static string DayText(DateOnly day) => day.ToString(day.Year == DateTime.Today.Year ? "M月d日（ddd）" : "yyyy年M月d日（ddd）", CultureInfo.GetCultureInfo("ja-JP"));
}

/// <summary>一覧の 1 段（見出しか、絵の並び）。</summary>
public sealed record ResultLine(string? Heading, string Count, IReadOnlyList<ResultItem> Items)
{
    public bool IsHeading => Heading is not null;

    public bool Same(ResultLine other) => Heading == other.Heading && Count == other.Count && Items.SequenceEqual(other.Items);
}
