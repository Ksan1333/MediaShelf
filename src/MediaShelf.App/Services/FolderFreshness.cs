using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace MediaShelf.App.Services;

/// <summary>開いたフォルダーの直下の一覧（名前・種類・更新日時・大きさ）。</summary>
public sealed record FolderListing(DateTime FolderWriteUtc, IReadOnlyList<FolderEntry> Entries)
{
    public string Signature { get; } = Hash(Entries);

    public bool Contains(string name) => Entries.Any(e => e.Name.Equals(name, StringComparison.OrdinalIgnoreCase));

    private static string Hash(IReadOnlyList<FolderEntry> entries)
    {
        var text = new StringBuilder();
        foreach (var e in entries.OrderBy(e => e.Name, StringComparer.OrdinalIgnoreCase))
            text.Append(e.Name.ToLowerInvariant()).Append('|').Append(e.IsDirectory ? 'd' : 'f').Append('|')
                .Append(e.WriteUtc.Ticks).Append('|').Append(e.Length).Append('\n');
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text.ToString())))[..32];
    }
}

public sealed record FolderEntry(string Name, bool IsDirectory, DateTime WriteUtc, long Length);

/// <summary>
/// フォルダーを開いたとき、走査し直さなくても中身が変わったかを見分ける（2026-11-13 ユーザー希望
/// 「いちいち走査しないと最新のデータを取れないの変な気がする。そのフォルダを開いたら ls した結果を最新にするってだけでもできないんだろうか」）。
/// 直下の一覧だけを読み（1 回のディレクトリの読み取り）、前に見た一覧と違えば、そのフォルダーだけを走査し直す。
/// 前に見ていないフォルダーは、最後の走査より新しいものがあるか・ライブラリにあるのにディスクにないものがあるかで決める。
/// 見た一覧は data フォルダーの folder-checks.json に残す（次の起動でも、閉じているあいだの変化に気づける）。
/// </summary>
public sealed class FolderFreshness(string? stateFile)
{
    /// <summary>覚えておくフォルダーの数（古いものから忘れる）。</summary>
    public const int Limit = 5000;

    private readonly Lock _gate = new(); // フォルダーを続けて開くと、別々のスレッドから同時に来る
    private Dictionary<string, Seen>? _seen;

    private sealed record Seen(string Signature, DateTime CheckedUtc);

    /// <summary>直下の一覧を読む（隠し・システムのものは除く）。読めなければ null。</summary>
    public static FolderListing? Read(string folder)
    {
        try
        {
            var dir = new DirectoryInfo(folder);
            if (!dir.Exists)
                return null;
            var entries = dir.EnumerateFileSystemInfos()
                .Where(i => (i.Attributes & (FileAttributes.Hidden | FileAttributes.System)) == 0)
                .Select(i => new FolderEntry(i.Name, i is DirectoryInfo, i.LastWriteTimeUtc, i is FileInfo f ? f.Length : 0))
                .ToList();
            return new FolderListing(dir.LastWriteTimeUtc, entries);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            return null;
        }
    }

    /// <summary>
    /// 走査し直したほうがよいか。<paramref name="libraryChildren"/> はライブラリにある、このフォルダーの直下の名前（作品のある名前）。
    /// </summary>
    public bool IsStale(string key, FolderListing listing, DateTime? lastScanUtc, IReadOnlyCollection<string> libraryChildren)
    {
        lock (_gate)
            if (Load().TryGetValue(key, out var seen))
                return seen.Signature != listing.Signature;
        if (lastScanUtc is not { } scanned)
            return true;
        return listing.FolderWriteUtc > scanned
            || listing.Entries.Any(e => e.WriteUtc > scanned)
            || libraryChildren.Any(name => !listing.Contains(name));
    }

    /// <summary>今の一覧を覚える（走査し直したあと・変わっていなかったとき）。</summary>
    public void Remember(string key, FolderListing listing)
    {
        lock (_gate)
        {
            var seen = Load();
            seen[key] = new Seen(listing.Signature, DateTime.UtcNow);
            if (seen.Count > Limit)
                foreach (var old in seen.OrderBy(p => p.Value.CheckedUtc).Take(seen.Count - Limit).Select(p => p.Key).ToList())
                    seen.Remove(old);
            Save(seen);
        }
    }

    private Dictionary<string, Seen> Load()
    {
        if (_seen is not null)
            return _seen;
        _seen = new Dictionary<string, Seen>(StringComparer.OrdinalIgnoreCase);
        try
        {
            if (stateFile is not null && File.Exists(stateFile)
                && JsonSerializer.Deserialize<Dictionary<string, Seen>>(File.ReadAllText(stateFile)) is { } saved)
                foreach (var (key, value) in saved)
                    _seen[key] = value;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException) { }
        return _seen;
    }

    private void Save(Dictionary<string, Seen> seen)
    {
        if (stateFile is null)
            return;
        try
        {
            var temp = stateFile + ".tmp";
            File.WriteAllText(temp, JsonSerializer.Serialize(seen));
            File.Move(temp, stateFile, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }
}
