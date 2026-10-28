using System.Text.Encodings.Web;
using System.Text.Json;

namespace MediaShelf.Organizing;

/// <summary>ジャーナルの 1 行。同じ Id で planned → done / failed の順に書く。</summary>
public sealed record JournalEntry(string Id, DateTime AtUtc, string Operation, string State, IReadOnlyList<PlannedMove> Moves, string? Error = null);

/// <summary>
/// ファイル操作のジャーナル（§5.11 ④）。実行の前に予定を、後に結果を JSON Lines で追記する。
/// planned のまま終わった操作は、中断（停電・強制終了）の手がかりになる（復旧の画面は P4）。
/// </summary>
public sealed class OperationJournal(string path)
{
    private static readonly JsonSerializerOptions Options = new()
    {
        // 日本語のパスを読めるまま残す
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    private readonly Lock _gate = new();

    public string FilePath { get; } = Path.GetFullPath(path);

    public void Append(JournalEntry entry)
    {
        var line = JsonSerializer.Serialize(entry, Options) + "\n";
        lock (_gate)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
            using var stream = new FileStream(FilePath, FileMode.Append, FileAccess.Write, FileShare.Read);
            using var writer = new StreamWriter(stream);
            writer.Write(line);
            writer.Flush();
            stream.Flush(flushToDisk: true);
        }
    }

    public IReadOnlyList<JournalEntry> ReadAll()
    {
        if (!File.Exists(FilePath))
            return [];
        return File.ReadLines(FilePath)
            .Where(l => l.Length > 0)
            .Select(l => JsonSerializer.Deserialize<JournalEntry>(l, Options)!)
            .ToList();
    }
}
