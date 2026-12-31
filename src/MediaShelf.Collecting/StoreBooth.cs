using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace MediaShelf.Collecting;

/// <summary>途中まで落とした BOOTH の商品（続きから落とすために覚える）。</summary>
/// <param name="Folder">作品のフォルダー。</param>
/// <param name="Files">落とし終えたファイル（ダウンロードの番号 → フォルダーの中の名前）。</param>
public sealed record BoothProgress(string Folder, IReadOnlyDictionary<string, string> Files);

// BOOTH のライブラリのページで読んだ商品（BoothItem）。保存はこの記録から始めるので、ライブラリに並んでいない商品は保存できない。
public sealed partial class Store
{
    const string BoothSchema = """
        CREATE TABLE IF NOT EXISTS booth_item(
            id TEXT PRIMARY KEY, item TEXT NOT NULL, read_at TEXT NOT NULL, folder TEXT, files TEXT) WITHOUT ROWID;
        """;

    /// <summary>ライブラリのページで読んだ商品を覚える（前に覚えたものは、新しい中身にする。途中まで落とした記録は残す）。</summary>
    public void RecordBooth(IReadOnlyCollection<BoothItem> items)
    {
        if (items.Count == 0) return;
        using var c = Open();
        using var tx = c.BeginTransaction();
        foreach (var item in items)
            Exec(c, "INSERT INTO booth_item(id, item, read_at) VALUES($id, $i, $now) ON CONFLICT(id) DO UPDATE SET item=excluded.item, read_at=excluded.read_at",
                ("$id", item.Id), ("$i", JsonSerializer.Serialize(item)), ("$now", Iso(Now)));
        tx.Commit();
    }

    /// <summary>ライブラリで読んだ商品。読んでいなければ null。</summary>
    public BoothItem? FindBooth(string id)
    {
        using var c = Open();
        if (Scalar(c, "SELECT item FROM booth_item WHERE id=$id", ("$id", id)) is not string json) return null;
        try { return JsonSerializer.Deserialize<BoothItem>(json); }
        catch (JsonException) { return null; }
    }

    /// <summary>途中まで落とした記録。なければ null。</summary>
    public BoothProgress? BoothProgressOf(string id)
    {
        using var c = Open();
        using var cmd = Cmd(c, "SELECT folder, files FROM booth_item WHERE id=$id AND folder IS NOT NULL", ("$id", id));
        using var r = cmd.ExecuteReader();
        if (!r.Read()) return null;
        try { return new(r.GetString(0), r.IsDBNull(1) ? new Dictionary<string, string>() : JsonSerializer.Deserialize<Dictionary<string, string>>(r.GetString(1)) ?? []); }
        catch (JsonException) { return null; }
    }

    /// <summary>途中まで落とした記録を書く（null なら消す。保存し終えたとき）。</summary>
    public void SetBoothProgress(string id, BoothProgress? progress)
    {
        using var c = Open();
        Exec(c, "UPDATE booth_item SET folder=$f, files=$n WHERE id=$id", ("$f", progress?.Folder), ("$n", progress is null ? null : JsonSerializer.Serialize(progress.Files)), ("$id", id));
    }
}
