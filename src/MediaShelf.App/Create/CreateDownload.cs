using CommunityToolkit.Mvvm.ComponentModel;

namespace MediaShelf.App.Create;

/// <summary>生成エンジンの「refs-save」の知らせ（参考画像の保存）。</summary>
public sealed record RefsSaveUpdate(string Key, string? Label, string State, int Done, int Total, string? Message, long[]? ImageIds = null, long[]? SavedIds = null)
{
    public DownloadUpdate AsDownload() => new(Key, string.IsNullOrWhiteSpace(Label) ? "参考画像" : Label, State == "running" ? "downloading" : State, Done, Total, "", Message, null, null);
}

/// <summary>モデルのダウンロード・参考画像の保存の 1 件。</summary>
public sealed partial class CreateDownload(string key) : ObservableObject
{
    public string Key { get; } = key;

    /// <summary>参考画像の保存（大きさではなく枚数で数える）。</summary>
    public bool IsRefs => Key.StartsWith("refs", StringComparison.Ordinal);

    [ObservableProperty]
    public partial string Name { get; set; } = "";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsActive), nameof(Detail), nameof(IsFailed))]
    public partial string State { get; set; } = "waiting";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Percent), nameof(Detail))]
    public partial long Received { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Percent), nameof(Detail))]
    public partial long? Total { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Detail))]
    public partial string? Message { get; set; }

    /// <summary>Civitai のモデルの番号（サイトのページに重ねたボタンの状態に使う）。</summary>
    public long? ModelId { get; private set; }

    public long? VersionId { get; private set; }

    /// <summary>保存を頼んだ画像（参考画像だけ）。</summary>
    public IReadOnlyList<long> ImageIds { get; set; } = [];

    public bool IsActive => State is "waiting" or "downloading" or "verifying";

    public bool IsFailed => State == "error";

    public double Percent => Total is > 0 and { } total ? Math.Min(100, Received * 100.0 / total) : 0;

    public string Detail => State switch
    {
        "waiting" => "待っています",
        "done" => IsRefs ? $"{Received:N0} 枚を保存しました" : "ComfyUI に置きました",
        "error" => Message ?? "失敗しました",
        "cancelled" => "やめました",
        _ when IsRefs => $"{Received:N0} / {Total:N0} 枚",
        _ => Total is { } all ? $"{Sizes.Text(Received)} / {Sizes.Text(all)}" : Sizes.Text(Received),
    };

    public void Apply(DownloadUpdate u) =>
        (Name, Received, Total, Message, ModelId, VersionId, State) = (u.Name, u.Received, u.Total, u.Message, u.ModelId ?? ModelId, u.VersionId ?? VersionId, u.State);
}

/// <summary>大きさの文（6.5 GB・812 MB）。</summary>
public static class Sizes
{
    public static string Text(long bytes) => bytes switch
    {
        >= 1L << 30 => $"{bytes / (double)(1L << 30):0.0} GB",
        >= 1L << 20 => $"{bytes / (double)(1L << 20):0} MB",
        _ => $"{Math.Max(1, bytes / 1024):N0} KB",
    };
}
