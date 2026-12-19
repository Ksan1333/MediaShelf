using System.Collections.Concurrent;
using System.Text.Json;

namespace MediaShelf.Scanning;

/// <summary>
/// 書庫の目録の内訳を、場所・大きさ・更新日時といっしょに覚える。大きさか更新日時が変わったものは、覚えていないものとして扱う。
/// file を渡すと、次の起動のために書いておく（なくしても、走査で読み直すだけ）。
/// </summary>
internal sealed class ArchiveMemory(string? file)
{
    /// <summary>覚え方や <see cref="ZipSummary"/> の数え方を変えたら上げる（前の版のファイルは捨てる）。</summary>
    private const int Version = 1;

    private const int MaxRemembered = 200_000;

    // まとめている間は 1 シリーズごとに走査するので、少し変わっただけでは書かない
    private const int SaveAfterChanges = 200;
    private static readonly TimeSpan SaveAfter = TimeSpan.FromMinutes(1);

    private static readonly JsonSerializerOptions Json = new() { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping }; // 日本語の名前を 6 倍にしない

    private sealed record Entry(long Length, long Modified, ZipSummary Summary);

    private sealed record Saved(int Version, Dictionary<string, Entry> Archives);

    private readonly Lazy<ConcurrentDictionary<string, Entry>> _entries = new(() => Load(file));
    private readonly Lock _saving = new();
    private int _changes;
    private long _savedAt = Environment.TickCount64 - (long)SaveAfter.TotalMilliseconds;

    public ZipSummary? Find(string path, long length, DateTime modifiedUtc) =>
        _entries.Value.TryGetValue(path, out var entry) && entry.Length == length && entry.Modified == modifiedUtc.Ticks ? entry.Summary : null;

    public void Remember(string path, long length, DateTime modifiedUtc, ZipSummary summary)
    {
        if (_entries.Value.Count >= MaxRemembered)
            _entries.Value.Clear();
        _entries.Value[path] = new(length, modifiedUtc.Ticks, summary);
        Interlocked.Increment(ref _changes);
    }

    public void Save()
    {
        if (file is null)
            return;
        lock (_saving)
        {
            if (_changes == 0 || _changes < SaveAfterChanges && Environment.TickCount64 - _savedAt < SaveAfter.TotalMilliseconds)
                return;
            _changes = 0;
            _savedAt = Environment.TickCount64;
            var temp = $"{file}.{Environment.ProcessId}.tmp"; // スマホから見るサーバー（別のプロセス）と重ならないように
            try
            {
                using (var stream = File.Create(temp))
                    JsonSerializer.Serialize(stream, new Saved(Version, new(_entries.Value)), Json);
                File.Move(temp, file, overwrite: true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                TryDelete(temp); // 書けなくても、次の起動で読み直すだけ
            }
        }
    }

    private static ConcurrentDictionary<string, Entry> Load(string? file)
    {
        try
        {
            if (file is not null && File.Exists(file))
            {
                using var stream = File.OpenRead(file);
                if (JsonSerializer.Deserialize<Saved>(stream, Json) is { Version: Version, Archives: { } archives })
                    return new(archives.Where(a => a.Value is { Summary: not null }), StringComparer.OrdinalIgnoreCase);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or NotSupportedException)
        {
            // 壊れている・ほかが使っている: 読み直す
        }
        return new(StringComparer.OrdinalIgnoreCase);
    }

    private static void TryDelete(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }
}
