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

    /// <summary>ほかのプログラムが開いていて書けないときに試す回数と、試す間隔（合わせて約 0.5 秒待つ）。</summary>
    private const int AppendAttempts = 10;

    private static readonly TimeSpan AppendRetryDelay = TimeSpan.FromMilliseconds(50);

    private readonly Lock _gate = new();

    public string FilePath { get; } = Path.GetFullPath(path);

    /// <summary>移す操作が終わったとき（移したファイル・フォルダーの、前と後のフルパス）。作品の名前の変更は相対パスで書くので、入れない。</summary>
    public event Action<IReadOnlyList<PlannedMove>>? Moved;

    public void Append(JournalEntry entry)
    {
        Write(entry);
        if (entry is { State: "done", Operation: "move" or "copy-move" or "folder-rename" or "folder-merge" or "folder-gather" })
            Moved?.Invoke(entry.Moves);
    }

    private void Write(JournalEntry entry)
    {
        var line = JsonSerializer.Serialize(entry, Options) + "\n";
        lock (_gate)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
            // 2026-11-20: ウイルス対策・バックアップのコピーなど、ほかのプログラムが一瞬だけ開いていることがあるので、少し待って何回か試す
            // （ずっと開かれたままなら、待ち続けずに例外を返す。移動の側は「移せませんでした」にする）
            for (var attempt = 1; ; attempt++)
            {
                try
                {
                    using var stream = new FileStream(FilePath, FileMode.Append, FileAccess.Write, FileShare.Read);
                    using var writer = new StreamWriter(stream);
                    writer.Write(line);
                    writer.Flush();
                    stream.Flush(flushToDisk: true);
                    return;
                }
                catch (IOException ex) when (attempt < AppendAttempts && IsSharingViolation(ex))
                {
                    Thread.Sleep(AppendRetryDelay);
                }
            }
        }
    }

    /// <summary>ほかのプログラムが開いているために開けなかったか（ERROR_SHARING_VIOLATION・ERROR_LOCK_VIOLATION）。</summary>
    private static bool IsSharingViolation(IOException ex) => (ex.HResult & 0xFFFF) is 32 or 33;

    public IReadOnlyList<JournalEntry> ReadAll() =>
        ReadLines(_ => true).Select(l => JsonSerializer.Deserialize<JournalEntry>(l, Options)!).ToList();

    /// <summary>
    /// operations のどれかの、done の行だけを読む（2026-11-22。重複のごみ箱で移したのに DB に残った分を、記録から直すため）。
    /// 記録は数十 MB になるので、行を全部は解析しない。読めない行（書いている途中で落ちた行など）は飛ばす。
    /// </summary>
    public IReadOnlyList<JournalEntry> ReadDone(params string[] operations)
    {
        var texts = operations.Select(o => "\"Operation\":" + JsonSerializer.Serialize(o, Options)).ToList();
        var entries = new List<JournalEntry>();
        foreach (var line in ReadLines(l => l.Contains("\"State\":\"done\"", StringComparison.Ordinal) && texts.Exists(t => l.Contains(t, StringComparison.Ordinal))))
        {
            JournalEntry? entry;
            try
            {
                entry = JsonSerializer.Deserialize<JournalEntry>(line, Options);
            }
            catch (JsonException)
            {
                continue;
            }
            if (entry is { Moves: not null, State: "done" } && operations.Contains(entry.Operation))
                entries.Add(entry);
        }
        return entries;
    }

    private List<string> ReadLines(Func<string, bool> keep)
    {
        if (!File.Exists(FilePath))
            return [];
        // 2026-11-20: 読んでいる間も書けるように開く。前は FileShare.Read で開いていたので、移し終わるたびに「中断した操作」を探して
        // 記録を読んでいる間に次の移動が予定を書こうとすると、「別のプロセスが使用中」で失敗して移せなかった（crash.log の「画面の処理の例外」）。
        // 書いている途中の行を読まないように、書くときと同じロックの中で行を読む（解析はロックの外で。記録は数 MB になるので、1 つの文字列にはしない）
        var lines = new List<string>();
        lock (_gate)
        {
            using var stream = new FileStream(FilePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var reader = new StreamReader(stream);
            while (reader.ReadLine() is { } line)
            {
                if (line.Length > 0 && keep(line))
                    lines.Add(line);
            }
        }
        return lines;
    }
}
