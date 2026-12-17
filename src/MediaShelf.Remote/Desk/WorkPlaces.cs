using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using MediaShelf.Remote.Data;
using MediaShelf.Remote.Files;
using MediaShelf.Remote.Shelf;

namespace MediaShelf.Remote.Desk;

/// <summary>
/// 整理の作品の中身を開くための、仮の公開フォルダー（2026-12-17 ユーザー希望「整理でファイルの中身を開けないので直して欲しい」）。
/// 写真・動画・本を開く道（/api/file・/api/list・/api/book など）は公開フォルダーの番号と場所で頼むが、整理の作品は公開していない場所にもある。
/// 本体が「整理に出してよい」と答えた作品だけに番号を付けて覚える（サーバーが動いている間だけ。読むだけ）。実際の場所は端末に送らない。
/// ファイルの作品はそのファイルだけ、フォルダーの作品はその中だけ、ファイルの束はその束のファイルだけを開ける。
/// </summary>
public sealed class WorkPlaces
{
    /// <summary>公開フォルダーの番号（1 から順）と重ならない、JavaScript の数で表せる範囲。</summary>
    private const long First = 1L << 52;
    private const int Limit = 50_000;

    private readonly ConcurrentDictionary<long, RemoteRoot> _places = new();

    public static bool IsWork(long root) => root >= First;

    public RemoteRoot? Find(long root) => _places.GetValueOrDefault(root);

    /// <summary>「R18 を出さない」を変えたときなど。見せてよいかは、次に一覧を読むときに本体が決め直す。</summary>
    public void Clear() => _places.Clear();

    /// <summary>作品の一覧の返事の「place」（実際の場所）を、開き方（file）に替える。</summary>
    public void Attach(JsonObject reply, IBookFiles? books)
    {
        if (reply["items"] is not JsonArray items) return;
        foreach (var item in items.OfType<JsonObject>())
        {
            var place = item["place"]?.GetValue<string>();
            var only = item["files"] is JsonArray files ? files.Select(f => f!.GetValue<string>()).ToHashSet(StringComparer.OrdinalIgnoreCase) : null;
            item.Remove("place");
            item.Remove("files");
            if (string.IsNullOrEmpty(place) || item["id"]?.GetValue<string>() is not { Length: > 0 } id) continue;
            var folder = item["single"]?.GetValue<bool>() != true;
            var name = Path.GetFileName(place);
            if (_places.Count >= Limit) _places.Clear();
            var number = First + (long)(BitConverter.ToUInt64(SHA256.HashData(Encoding.UTF8.GetBytes(id))) & (ulong)(First - 1));
            _places[number] = new RemoteRoot(number, name, only is null ? place : Path.GetDirectoryName(place)!, Writable: false) { Only = only };
            item["file"] = new JsonObject
            {
                ["root"] = number,
                ["name"] = name,
                ["kind"] = folder ? "dir" : MediaInfo.KindName(MediaInfo.KindOf(name)),
                ["open"] = folder ? null : MediaInfo.OpenAs(name) ?? (books?.CanOpen(name) == true ? "book" : null),
                ["mime"] = folder ? null : MediaInfo.MimeOf(name),
            };
        }
    }
}
