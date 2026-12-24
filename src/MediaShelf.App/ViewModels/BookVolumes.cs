using System.IO;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using CommunityToolkit.Mvvm.ComponentModel;
using MediaShelf.Organizing;
using MediaShelf.Reading;

namespace MediaShelf.App.ViewModels;

/// <summary>
/// 巻ごとの書庫をまとめた書庫を 1 巻ずつ読むときの、書庫と巻の一覧（ADR 0012。2026-11-29 ユーザー希望
/// 「rar で複数入った書庫がある場合は、その巻だけビュワーを開いて残りはサイドバーで枝分かれさせて他の巻をひらけるようにして」）。
/// 巻を移っても同じものを次の巻のビューアに渡す（取り出した巻・枝の表紙・しおりをそのまま使う）。
/// 書庫を閉じるのは巻のビューア（<see cref="NestedArchivePageSource.OpenVolume"/> で渡した巻をすべて閉じたとき）。
/// </summary>
public sealed class BookVolumeSet
{
    public BookVolumeSet(NestedArchivePageSource bundle, string workId, IEnumerable<int> bookmarks)
    {
        Bundle = bundle;
        WorkId = workId;
        Bookmarks = [.. bookmarks];
        var volumes = bundle.Volumes;
        var labels = BookVolumeItem.Labels(volumes.Select(v => v.Name).ToList());
        Items = [.. volumes.Select((v, i) => new BookVolumeItem(i, v.Name, labels[i], v.PageCount, i == volumes.Count - 1, v.Size))];
    }

    public NestedArchivePageSource Bundle { get; }

    /// <summary>この書庫の作品（サイドバーで、この作品の行の下にだけ巻を出す）。</summary>
    public string WorkId { get; }

    /// <summary>サイドバーの枝に出す巻（書庫の中の名前の自然順）。</summary>
    public IReadOnlyList<BookVolumeItem> Items { get; }

    /// <summary>しおり（書庫の全体でのページ番号。巻を移っても DB から読み直さずに使う）。</summary>
    public SortedSet<int> Bookmarks { get; }

    /// <summary>このあいだに開いた巻で最後に見ていたページ（巻の中の番号。別の巻を見てから戻ったら、そのページから）。</summary>
    public Dictionary<int, int> LastPages { get; } = [];

    /// <summary>開いている巻。</summary>
    public int Current { get; private set; }

    public void SetCurrent(int index)
    {
        Current = index;
        foreach (var item in Items)
            item.IsCurrent = item.Index == index;
    }

    /// <summary>サイドバーの枝で選んだ巻（開いている巻とは別。巻を変えて書庫を開き直すと、選択はなくなる）。</summary>
    public IReadOnlyList<BookVolumeItem> Picked => [.. Items.Where(i => i.IsPicked)];

    /// <summary>範囲で選ぶときの起点（最後に選んだ巻。なければ開いている巻）。</summary>
    private int? pickAnchor;

    public void TogglePick(BookVolumeItem item)
    {
        item.IsPicked = !item.IsPicked;
        pickAnchor = item.Index;
    }

    /// <summary>起点から item までを選ぶ（それまでの選択は置き換える）。</summary>
    public void PickRange(BookVolumeItem item)
    {
        var from = pickAnchor ?? Current;
        foreach (var i in Items)
            i.IsPicked = i.Index >= Math.Min(from, item.Index) && i.Index <= Math.Max(from, item.Index);
    }

    public void PickAll()
    {
        foreach (var item in Items)
            item.IsPicked = true;
    }

    public void ClearPicks()
    {
        pickAnchor = null;
        foreach (var item in Items)
            item.IsPicked = false;
    }

    /// <summary>
    /// 枝に出す表紙（巻の 1 ページ目を縮めて読む。裏のスレッドで呼ぶ）。読めない・デコードできないページは null。
    /// 巻のビューアをすべて閉じたあと（書庫を閉じたあと）は ObjectDisposedException。
    /// </summary>
    public BitmapSource? ReadCover(int index, int width)
    {
        byte[] bytes;
        using (var volume = Bundle.OpenVolume(index)) // 読む間は、取り出した巻を消さない
        {
            try
            {
                bytes = volume.ReadPage(0);
            }
            catch (Exception ex) when (ex is ReadingException or IOException or InvalidDataException or UnauthorizedAccessException)
            {
                return null;
            }
        }
        try
        {
            var image = new BitmapImage();
            image.BeginInit();
            image.CacheOption = BitmapCacheOption.OnLoad;
            image.CreateOptions = BitmapCreateOptions.IgnoreColorProfile;
            image.DecodePixelWidth = width;
            image.StreamSource = new MemoryStream(bytes);
            image.EndInit();
            image.Freeze();
            return Services.PhotoUpright.Apply(image, Services.PhotoUpright.Of(bytes));
        }
        catch (Exception ex) when (ex is NotSupportedException or FileFormatException or InvalidOperationException or ArgumentException
            or OverflowException or IOException or System.Runtime.InteropServices.COMException)
        {
            return null;
        }
    }
}

/// <summary>サイドバーの枝の 1 巻。</summary>
public sealed partial class BookVolumeItem(int index, string name, string label, int pageCount, bool isLast, long size = 0) : ObservableObject
{
    /// <summary>書庫の中の巻の番号（0 から）。</summary>
    public int Index { get; } = index;

    /// <summary>書庫の中の名前（拡張子まで）。</summary>
    public string Name { get; } = name;

    /// <summary>枝に出す名前（<see cref="Labels"/>）。</summary>
    public string Label { get; } = label;

    public int PageCount { get; } = pageCount;

    /// <summary>書庫の中の巻の大きさ（バイト。分からなければ 0）。</summary>
    public long Size { get; } = size;

    /// <summary>枝の右に出す大きさ（「56 MB」。分からなければ空）。</summary>
    public string SizeText => Size > 0 ? WorkRow.FormatSize(Size) : "";

    /// <summary>枝のいちばん下（線をこの巻の中ほどで止める）。</summary>
    public bool IsLast { get; } = isLast;

    public string ToolTip => $"{Name}（{Detail}）" + (VolumeMarks.Describe(Name) is { } mark ? "\n" + mark : "");

    /// <summary>「180 ページ・56 MB」。</summary>
    public string Detail => $"{PageCount:N0} ページ" + (Size > 0 ? $"・{SizeText}" : "");

    /// <summary>ビューアで開いている巻。</summary>
    [ObservableProperty]
    public partial bool IsCurrent { get; set; }

    /// <summary>枝で選んでいる（Ctrl・Shift・丸。まとめて削除する相手）。</summary>
    [ObservableProperty]
    public partial bool IsPicked { get; set; }

    [ObservableProperty]
    public partial ImageSource? Thumbnail { get; set; }

    /// <summary>
    /// 枝に出す巻の名前: 拡張子を除き、すべての巻に共通する頭を、区切り（空白・_・-・.）のところまで除く
    /// （例「架空の本 第01巻.rar」「架空の本 第02巻.rar」→「第01巻」「第02巻」。数字や語の途中では切らない）。
    /// 巻が 1 つのとき・除くと名前が残らない巻があるときは、拡張子を除いただけの名前。
    /// </summary>
    public static IReadOnlyList<string> Labels(IReadOnlyList<string> names)
    {
        var stems = names.Select(n => Path.GetFileNameWithoutExtension(n) is { Length: > 0 } stem ? stem : n).ToList();
        if (stems.Count < 2)
            return stems;
        var common = stems[0].Length;
        foreach (var stem in stems.Skip(1))
        {
            var n = 0;
            while (n < common && n < stem.Length && stem[n] == stems[0][n])
                n++;
            common = n;
        }
        while (common > 0 && !IsSeparator(stems[0][common - 1]))
            common--;
        if (common == 0 || stems.Any(s => s[common..].Trim().Length == 0))
            return stems;
        return [.. stems.Select(s => s[common..].Trim())];
    }

    private static bool IsSeparator(char c) => char.IsWhiteSpace(c) || c is '_' or '-' or '.';
}
