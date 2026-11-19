using System.IO;
using MediaShelf.Core.Catalog;

namespace MediaShelf.App.Services;

/// <summary>
/// 起動したときの自動のタグで、もう当てた作品を覚えておく（2026-11-19）。前は起動のたびに 18 万件すべてに規則（AutoTags.For）を当て、
/// 付けたことのある名前を DB から 160 万件読んでいた。規則が読む値（ID・題・パス・単位・名前の事実）の指紋を作品ごとに残し、
/// 指紋が変わった作品・新しい作品にだけ当てる。規則（このアプリと Core のビルド）が変わったら、全部に当て直す。
/// 走査で取り込んだ作品には、走査のときに当てている（LibraryService.ApplyScanRead）。
/// </summary>
public static class AutoTagState
{
    public const string FileName = "autotags.state";

    private static ReadOnlySpan<byte> Magic => "MSAT"u8;

    /// <summary>
    /// 規則の版。AutoTags の規則は TagNames・AutoGrouping などコードで決まるので、それを含むアセンブリのビルドの ID を使う
    /// （ソースが変わると変わる。変わったら全部に当て直す）。
    /// </summary>
    public static (Guid App, Guid Core) RulesStamp { get; } =
        (typeof(AutoTags).Assembly.ManifestModule.ModuleVersionId, typeof(TagNames).Assembly.ManifestModule.ModuleVersionId);

    /// <summary>作品の、規則が読む値の指紋（FNV-1a 64bit。同じ値ならいつも同じ）。</summary>
    public static ulong Fingerprint(WorkSummary work)
    {
        var hash = 14695981039346656037UL;
        void Add(string? text)
        {
            if (text is not null)
                foreach (var c in text)
                    hash = (hash ^ c) * 1099511628211UL;
            hash = (hash ^ 0xFFFF) * 1099511628211UL; // 区切り（null と "" も分ける）
            if (text is null)
                hash = (hash ^ 0xFFFE) * 1099511628211UL;
        }
        Add(work.Id);
        Add(work.Title);
        Add(work.SourcePath);
        Add(((int)work.Unit).ToString(System.Globalization.CultureInfo.InvariantCulture));
        foreach (var fact in work.Facts)
        {
            Add(fact.Field);
            Add(fact.Value);
            Add(fact.Pattern);
        }
        return hash;
    }

    /// <summary>前に当てた作品の指紋（ない・壊れている・規則が変わったなら null。全部に当てる）。</summary>
    public static HashSet<ulong>? Read(string dataDirectory)
    {
        try
        {
            var path = Path.Combine(dataDirectory, FileName);
            if (!File.Exists(path))
                return null;
            using var reader = new BinaryReader(File.OpenRead(path));
            if (!reader.ReadBytes(4).AsSpan().SequenceEqual(Magic))
                return null;
            var (app, core) = (new Guid(reader.ReadBytes(16)), new Guid(reader.ReadBytes(16)));
            if ((app, core) != RulesStamp)
                return null;
            var count = reader.ReadInt32();
            if (count < 0 || count > (reader.BaseStream.Length - reader.BaseStream.Position) / 8)
                return null;
            var set = new HashSet<ulong>(count);
            for (var i = 0; i < count; i++)
                set.Add(reader.ReadUInt64());
            return set;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return null;
        }
    }

    /// <summary>当てた作品の指紋を残す（書けなくても、次の起動で全部に当てるだけなので黙って諦める）。</summary>
    public static void Write(string dataDirectory, IReadOnlyCollection<ulong> fingerprints)
    {
        var path = Path.Combine(dataDirectory, FileName);
        var temp = path + ".tmp";
        try
        {
            using (var writer = new BinaryWriter(File.Create(temp)))
            {
                writer.Write(Magic);
                writer.Write(RulesStamp.App.ToByteArray());
                writer.Write(RulesStamp.Core.ToByteArray());
                writer.Write(fingerprints.Count);
                foreach (var print in fingerprints)
                    writer.Write(print);
            }
            File.Move(temp, path, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            try { File.Delete(temp); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        }
    }
}
