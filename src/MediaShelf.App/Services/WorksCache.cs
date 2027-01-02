using System.IO;
using System.IO.Compression;
using MediaShelf.Core.Catalog;
using MediaShelf.Core.Model;

namespace MediaShelf.App.Services;

/// <summary>
/// 起動を速くする作品の一覧のキャッシュ（2026-11-12 ユーザー希望「ライブラリを開くと読み込みに時間がかかる…キャッシュから読み込んで」）。
/// DB から作品を読むと 28 万件・タグ 230 万件で 9 秒ほどかかる。前回 DB から読んだ一覧をファイルに残しておき、
/// 起動したらまずそれを出して、裏で DB を読み直す。DB と違っていたときだけ一覧を差し替える（キャッシュは表示を速くするだけで、正しさは DB が決める）。
/// フォルダーの設定から決まる Policy は残さない（読んだあとに今の設定で付ける）。
/// 文字列は表にまとめ（同じタグ・同じルートは 1 つ）、番号で指す。
/// </summary>
public static class WorksCache
{
    public const string FileName = "works.cache";

    // 形式か並び（CatalogStore.WorkOrder）を変えたら上げる（古いキャッシュは読まずに DB から読む）。
    // 2: 2026-11-20 並びをエクスプローラーと同じにした（前の並びのキャッシュを出すと、差分で入れる位置の二分探索が合わない）
    // 3: 2026-11-21 AI が決めた年齢区分（AiAgeRating）を足した
    // 4: 2026-11-22 ★評価（Rating）と色ラベル（ColorLabel）を足した
    // 5: 2026-12-23 売り場の年齢区分（SiteAgeRating）を足した
    // 6: 2027-01-02 ローマ字の名前の作品を、日本語の題名の位置に並べる
    private const int Version = 6;
    private static ReadOnlySpan<byte> Magic => "MSWC"u8;

    /// <summary>作品の一覧をバイト列にする（同じ一覧なら同じバイト列。DB と同じかを比べるのにも使う）。</summary>
    public static byte[] Serialize(IReadOnlyList<WorkSummary> works)
    {
        var strings = new Dictionary<string, int>(StringComparer.Ordinal);
        var table = new List<string>();
        int Ref(string? text)
        {
            if (text is null)
                return 0;
            if (!strings.TryGetValue(text, out var index))
            {
                table.Add(text);
                strings[text] = index = table.Count; // 0 は null
            }
            return index;
        }

        using var body = new MemoryStream();
        using (var w = new BinaryWriter(body, System.Text.Encoding.UTF8, leaveOpen: true))
        {
            w.Write7BitEncodedInt(works.Count);
            foreach (var work in works)
            {
                w.Write7BitEncodedInt(Ref(work.Id));
                w.Write7BitEncodedInt(Ref(work.RootId));
                w.Write7BitEncodedInt(Ref(work.SourcePath));
                w.Write((byte)work.Unit);
                w.Write((byte)work.Kind);
                w.Write7BitEncodedInt(Ref(work.Title));
                w.Write((byte)work.AgeRating);
                w.Write((byte)(work.AiAgeRating is { } ai ? (int)ai + 1 : 0)); // 0 は AI で読んでいない
                w.Write((byte)(work.SiteAgeRating is { } site ? (int)site + 1 : 0));
                w.Write((byte)work.Rating);
                w.Write((byte)work.ColorLabel);
                w.Write7BitEncodedInt(Ref(work.Reason));
                w.Write((byte)work.Availability);
                w.Write(work.SizeBytes);
                w.Write(work.UpdatedAt.ToBinary());
                w.Write7BitEncodedInt(Ref(work.ThumbnailPath));
                w.Write((byte)work.ThumbnailMode);
                w.Write7BitEncodedInt(Ref(work.MainExtension));
                w.Write7BitEncodedInt(Ref(work.PreviousName));
                byte flags = 0;
                if (work.NeedsReview) flags |= 1;
                if (work.IsFavorite) flags |= 2;
                if (work.HasAiTags) flags |= 4;
                if (work.AgeRatingIsManual) flags |= 8;
                if (work.ModifiedAt is not null) flags |= 16;
                if (work.ReviewedAt is not null) flags |= 32;
                w.Write(flags);
                w.Write(work.CreatedAt.ToBinary());
                if (work.ModifiedAt is { } modified)
                    w.Write(modified.ToBinary());
                if (work.ReviewedAt is { } reviewed)
                    w.Write(reviewed.ToBinary());
                w.Write(work.PlayTime.Ticks);
                w.Write7BitEncodedInt(work.Tags.Count);
                foreach (var tag in work.Tags)
                    w.Write7BitEncodedInt(Ref(tag));
                w.Write7BitEncodedInt(work.Facts.Count);
                foreach (var fact in work.Facts)
                {
                    w.Write7BitEncodedInt(Ref(fact.Field));
                    w.Write7BitEncodedInt(Ref(fact.Value));
                    w.Write7BitEncodedInt(Ref(fact.Pattern));
                }
            }
        }

        using var output = new MemoryStream();
        output.Write(Magic);
        using (var w = new BinaryWriter(output, System.Text.Encoding.UTF8, leaveOpen: true))
        {
            w.Write(Version);
            using var zip = new DeflateStream(output, CompressionLevel.Fastest, leaveOpen: true);
            using var z = new BinaryWriter(zip, System.Text.Encoding.UTF8);
            z.Write7BitEncodedInt(table.Count);
            foreach (var text in table)
                z.Write(text);
            body.Position = 0;
            z.Flush();
            body.CopyTo(zip);
        }
        return output.ToArray();
    }

    /// <summary>バイト列から作品の一覧に戻す。形式が違う・壊れていれば null。</summary>
    public static List<WorkSummary>? Deserialize(byte[] data)
    {
        try
        {
            if (data.Length < 8 || !data.AsSpan(0, 4).SequenceEqual(Magic) || BitConverter.ToInt32(data, 4) != Version)
                return null;
            using var zip = new DeflateStream(new MemoryStream(data, 8, data.Length - 8), CompressionMode.Decompress);
            using var r = new BinaryReader(new BufferedStream(zip, 1 << 16), System.Text.Encoding.UTF8);
            var table = new string?[r.Read7BitEncodedInt() + 1];
            for (var i = 1; i < table.Length; i++)
                table[i] = r.ReadString();
            string? Text() => table[r.Read7BitEncodedInt()];
            string Required() => Text() ?? throw new InvalidDataException();

            var count = r.Read7BitEncodedInt();
            var works = new List<WorkSummary>(count);
            for (var i = 0; i < count; i++)
            {
                var id = Required();
                var rootId = Required();
                var sourcePath = Required();
                var unit = (WorkUnit)r.ReadByte();
                var kind = (MediaKind)r.ReadByte();
                var title = Required();
                var ageRating = (AgeRating)r.ReadByte();
                var aiAgeRating = r.ReadByte() is var ai and > 0 ? (AgeRating?)(ai - 1) : null;
                var siteAgeRating = r.ReadByte() is var site and > 0 ? (AgeRating?)(site - 1) : null;
                var rating = (int)r.ReadByte();
                var colorLabel = (ColorLabel)r.ReadByte();
                var reason = Text();
                var availability = (Availability)r.ReadByte();
                var size = r.ReadInt64();
                var updated = DateTime.FromBinary(r.ReadInt64());
                var thumbnailPath = Text();
                var thumbnailMode = (ThumbnailMode)r.ReadByte();
                var mainExtension = Text();
                var previousName = Text();
                var flags = r.ReadByte();
                var created = DateTime.FromBinary(r.ReadInt64());
                DateTime? modified = (flags & 16) != 0 ? DateTime.FromBinary(r.ReadInt64()) : null;
                DateTime? reviewed = (flags & 32) != 0 ? DateTime.FromBinary(r.ReadInt64()) : null;
                var playTime = new TimeSpan(r.ReadInt64());
                var tags = new string[r.Read7BitEncodedInt()];
                for (var t = 0; t < tags.Length; t++)
                    tags[t] = Required();
                var facts = new NameFact[r.Read7BitEncodedInt()];
                for (var f = 0; f < facts.Length; f++)
                    facts[f] = new NameFact(Required(), Required(), Required());
                works.Add(new WorkSummary(id, rootId, sourcePath, unit, kind, title, ageRating, (flags & 1) != 0, reason, availability, size, updated,
                    thumbnailPath, thumbnailMode)
                {
                    MainExtension = mainExtension,
                    PreviousName = previousName,
                    IsFavorite = (flags & 2) != 0,
                    HasAiTags = (flags & 4) != 0,
                    AgeRatingIsManual = (flags & 8) != 0,
                    AiAgeRating = aiAgeRating,
                    SiteAgeRating = siteAgeRating,
                    Rating = rating,
                    ColorLabel = colorLabel,
                    CreatedAt = created,
                    ModifiedAt = modified,
                    ReviewedAt = reviewed,
                    PlayTime = playTime,
                    Tags = tags,
                    Facts = facts,
                });
            }
            return works;
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or IndexOutOfRangeException or ArgumentException or OverflowException or FormatException)
        {
            return null;
        }
    }

    // ファイルの形（2026-11-19）: 「MSWT」＋ DB の印（文字列。なければ空）＋ Serialize の中身。
    // 印は DB から読んだ一覧のときだけ書く（CatalogDatabase.BeginWorksSnapshot）。起動したとき DB の印が同じなら、DB を読み直さない。
    // 前の形（Serialize の中身だけ。「MSWC」で始まる）も読む（印はなし）。
    private static ReadOnlySpan<byte> FileMagic => "MSWT"u8;

    /// <summary>キャッシュのファイルの中身。Payload は Serialize の結果、Token は書いたときの DB の印（なければ null）。</summary>
    public sealed record CacheFile(byte[] Payload, string? Token);

    /// <summary>比べるための中身の指紋（中身のバイト列を持ち続けない）。</summary>
    public static byte[] Hash(byte[] payload) => System.Security.Cryptography.SHA256.HashData(payload);

    /// <summary>キャッシュのファイルを読む（ない・読めなければ null）。</summary>
    public static CacheFile? ReadFile(string dataDirectory)
    {
        try
        {
            var path = Path.Combine(dataDirectory, FileName);
            if (!File.Exists(path))
                return null;
            var data = File.ReadAllBytes(path);
            if (data.Length < 5 || !data.AsSpan(0, 4).SequenceEqual(FileMagic))
                return new CacheFile(data, null); // 前の形
            using var reader = new BinaryReader(new MemoryStream(data, 4, data.Length - 4), System.Text.Encoding.UTF8);
            var token = reader.ReadString();
            var start = 4 + (int)reader.BaseStream.Position;
            return new CacheFile(data[start..], token.Length == 0 ? null : token);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or EndOfStreamException or FormatException)
        {
            return null;
        }
    }

    /// <summary>キャッシュのファイルを書き換える（一時ファイルに書いてから置き換える。書けなくても動作には困らないので黙って諦める）。</summary>
    public static void WriteFile(string dataDirectory, byte[] payload, string? token)
    {
        var path = Path.Combine(dataDirectory, FileName);
        var temp = path + ".tmp";
        try
        {
            using (var stream = new FileStream(temp, FileMode.Create, FileAccess.Write, FileShare.None))
            using (var writer = new BinaryWriter(stream, System.Text.Encoding.UTF8))
            {
                writer.Write(FileMagic);
                writer.Write(token ?? "");
                writer.Write(payload);
            }
            File.Move(temp, path, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            try { File.Delete(temp); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        }
    }
}
