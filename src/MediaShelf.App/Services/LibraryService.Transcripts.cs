using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using MediaShelf.App.Transcription;
using MediaShelf.Core.Jobs;
using MediaShelf.Core.Model;
using MediaShelf.Data;
using MediaShelf.Organizing;
using Microsoft.Data.Sqlite;

namespace MediaShelf.App.Services;

/// <param name="Done">終わった数。</param>
/// <param name="Part">今のファイルの進み（0〜1）。生成が終わるのを待っている間は null。</param>
public sealed record TranscribeProgress(int Done, double? Part);

/// <summary>動画と音声の文字起こし（docs/design/features/search.md B）。元のファイルは読むだけで、結果は index.db に置く。</summary>
public sealed partial class LibraryService
{
    private static readonly TimeSpan GpuCheck = TimeSpan.FromSeconds(2);

    /// <summary>文字に起こすもの（入れていなければ null。テストでは偽物に替える）。</summary>
    public Func<ITranscriber?> TranscriberFactory { get; set; } = () => WhisperTools.Open(store.DataDirectory);

    public static bool CanTranscribe(string path) => FileClassifier.Classify(path) is FileCategory.Video or FileCategory.Audio;

    /// <summary>起こした文。前の起こし方で残った長い繰り返し（「あああ…」600 字など）は、読むときに縮め、誰も言っていない文は外す（<see cref="SpokenGhosts"/>）。</summary>
    public (TranscriptInfo Info, IReadOnlyList<SpokenLine> Lines)? GetTranscript(string path) =>
        _index.Value.GetTranscript(CatalogStore.PathKey(path)) is { } found ? (found.Info, SpokenGhosts.Remove(SpokenRepeats.Shorten(found.Lines))) : null;

    /// <summary>
    /// 1 本ごとの記録（データの場所の transcribe.log。名前は入れず、パスの要約の 8 文字だけ）。
    /// 起こせたのに行が少ないとき、音・声の判定・プログラムのどこで減ったかを見る（2026-12-21）。
    /// </summary>
    private void WriteTranscribeLog(string path, long size, IReadOnlyList<SpokenLine> lines, TimeSpan elapsed, ITranscriber transcriber)
    {
        try
        {
            var id = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(CatalogStore.PathKey(path))))[..8];
            var last = lines.Count == 0 ? 0 : lines[^1].EndMs / 1000;
            File.AppendAllText(Path.Combine(store.DataDirectory, "transcribe.log"), string.Create(CultureInfo.InvariantCulture,
                $"{DateTime.Now:yyyy-MM-dd HH:mm:ss} {id} {transcriber.ModelName} {size / 1e6:0} MB 行 {lines.Count} 最後 {last / 60}:{last % 60:00} かかった {elapsed.TotalSeconds:0} 秒 | {transcriber.Note}{Environment.NewLine}"));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // 記録だけなので、書けなくても続ける
        }
    }

    /// <summary>R18 の言葉と書き方（AdultSpeech）で起こしたものは、モデルの名前の後ろにこれを付けて残す。</summary>
    public const string AdultModelMark = " r18";

    /// <summary>
    /// まとめて起こすとき、起こし終わったファイルを外す（中身が変わらず、今の起こし方で、R18 の書き方かどうかも同じもの）。
    /// R18 にしたメディアの作品は、R18 の書き方で起こし直す。
    /// </summary>
    /// <param name="english">英語で起こすと頼んだか。英語で起こしてあるものは、頼まなくても英語のまま（起こし終わったものとして飛ばす）。</param>
    public IReadOnlyList<string> NotYetTranscribed(IReadOnlyList<string> paths, Func<string, bool> adult, Func<string, bool>? english = null)
    {
        var known = _index.Value.GetTranscribed();
        var wrong = _index.Value.TranscriptsInWrongLanguage();
        return [.. paths.Where(path =>
        {
            if (!known.TryGetValue(CatalogStore.PathKey(path), out var made) || made.State != TextState.Done || IsOldMethod(made, wrong.Contains(made.Key)))
                return true;
            var file = new FileInfo(path);
            var inEnglish = IsEnglish(made);
            return !file.Exists || made.Size != file.Length || made.ModifiedAt != FileWatcher.StampOf(file.LastWriteTimeUtc)
                || english?.Invoke(path) == true && !inEnglish
                || made.Model.EndsWith(AdultModelMark, StringComparison.Ordinal) != (adult(path) && !inEnglish && english?.Invoke(path) != true);
        })];
    }

    /// <summary>英語で起こしたもの（モデルの名前に <see cref="EnglishModelMark"/>）。</summary>
    public static bool IsEnglish(TranscriptInfo made) => made.Model.Split(' ').Contains(EnglishModelMark.Trim(), StringComparer.Ordinal);

    /// <summary>このうち、英語で起こしてあるもの（起こし直しても英語のままにする）。</summary>
    public HashSet<string> TranscribedInEnglish(IEnumerable<string> paths)
    {
        var known = _index.Value.GetTranscribed();
        return paths.Where(p => known.TryGetValue(CatalogStore.PathKey(p), out var made) && IsEnglish(made)).ToHashSet(StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>文字に起こしたファイルのキー（音を読み取れなかったものは除く）。</summary>
    public IReadOnlyList<string> TranscribedKeys() => [.. _index.Value.GetTranscribed().Values.Where(t => t.State == TextState.Done).Select(t => t.Key)];

    /// <summary>
    /// これより前に起こしたものは、前の起こし方（声の判定が喘ぎ声・BGM の多い動画の 98% を捨て、初めの 1〜2 分しか文字にならなかった。
    /// 前の文を手がかりにして同じ行を何百回も繰り返した）なので、自動で起こすフォルダーでは、まだのものに続けて起こし直す（2026-12-21）。
    /// </summary>
    public static readonly DateTime OldMethodBeforeUtc = new(2026, 12, 21, 11, 20, 0, DateTimeKind.Utc);

    /// <summary>日本語・英語に決めて起こしたものは、モデルの名前の後ろにこれを付けて残す（R18 の印より前）。</summary>
    public const string JapaneseModelMark = " ja", EnglishModelMark = " en";

    /// <summary>
    /// 前の起こし方で起こしたものか。wrongLanguage は、起こした文が日本語にも英語にも見えない（<see cref="IndexStore.TranscriptsInWrongLanguage"/>。文のないものは false）。
    /// 言葉を自動で決めていたころに起こしたもので、そう見えるもの（日本語の動画を韓国語などと取り違えたもの。2026-12-22）も起こし直す。
    /// 英語だけの文は、英語の動画かもしれないので起こし直さない（文字の欄で知らせる）。
    /// </summary>
    public static bool IsOldMethod(TranscriptInfo made, bool wrongLanguage, DateTime? oldMethodBeforeUtc = null) =>
        made.MadeAt.ToUniversalTime() < (oldMethodBeforeUtc ?? OldMethodBeforeUtc)
        || wrongLanguage && !LanguageWasSet(made);

    /// <summary>言葉を日本語・英語に決めて起こしたもの（2026-12-22 から）。</summary>
    public static bool LanguageWasSet(TranscriptInfo made) => made.Model.Split(' ') is var parts
        && (parts.Contains(JapaneseModelMark.Trim(), StringComparer.Ordinal) || parts.Contains(EnglishModelMark.Trim(), StringComparer.Ordinal));

    /// <summary>
    /// フォルダーの中の、まだ起こしていない・変わった動画と音声。そのあとに、前の起こし方で起こしたもの（<see cref="OldMethodBeforeUtc"/>）を並べる。
    /// 消したファイルの分は、ここで外す（つながっていないドライブの分は残す）。
    /// </summary>
    public IReadOnlyList<string> FindUntranscribed(IReadOnlyCollection<string> folders, CancellationToken cancel = default, DateTime? oldMethodBeforeUtc = null)
    {
        var oldBefore = oldMethodBeforeUtc ?? OldMethodBeforeUtc;
        var redo = new SortedDictionary<string, string>(StringComparer.Ordinal);
        var known = _index.Value.GetTranscribed();
        var wrong = _index.Value.TranscriptsInWrongLanguage();
        _index.Value.ForgetTranscripts([.. known.Values.TakeWhile(_ => !cancel.IsCancellationRequested).Where(t => !File.Exists(t.Path) && Directory.Exists(Path.GetPathRoot(t.Path))).Select(t => t.Key)]);
        var mirrors = MirrorTargetFolders().ToHashSet(StringComparer.OrdinalIgnoreCase);
        var due = new SortedDictionary<string, string>(StringComparer.Ordinal);
        foreach (var folder in folders.Where(Directory.Exists))
            WalkFiles(folder, f => !mirrors.Contains(f), file =>
            {
                var key = CatalogStore.PathKey(file.FullName);
                if (!CanTranscribe(file.FullName))
                    return;
                if (!(known.TryGetValue(key, out var old) && old.Size == file.Length && old.ModifiedAt == FileWatcher.StampOf(file.LastWriteTimeUtc)))
                    due[key] = file.FullName;
                else if (old.State == TextState.Done && IsOldMethod(old, wrong.Contains(key), oldBefore))
                    redo[key] = file.FullName;
            }, _ => { }, [], null, cancel);
        return [.. due.Values, .. redo.Values];
    }

    /// <summary>文字に起こす（UI スレッドの外で呼ぶ）。1 つごとに残す。</summary>
    /// <param name="gpuBusy">「作る」が GPU を使っている。使い始めたら譲り、終わったらそのファイルの初めからやり直す。</param>
    /// <param name="finished">1 つ終わるたびに（起こせなかったものは理由つき）。</param>
    /// <param name="adult">R18 の作品のファイルか（言葉と書き方を変える。AdultSpeech。英語のときは変えない）。</param>
    /// <param name="english">英語として起こすファイルか（ほかは日本語に決める）。</param>
    /// <exception cref="IOException">文字起こしのプログラムが動かない（ほかのファイルも同じなので、そこで止める）。</exception>
    public IndexResult Transcribe(IReadOnlyList<string> paths, Func<bool> gpuBusy, Action<TranscribeProgress>? progress = null, Action<string, string?>? finished = null,
        JobTurns? turns = null, CancellationToken cancel = default, Func<string, bool>? adult = null, Func<string, bool>? english = null)
    {
        var transcriber = TranscriberFactory() ?? throw new IOException("文字起こしのプログラムが入っていません");
        void Use(Func<IReadOnlyList<JobResource>> resources, Action work)
        {
            if (turns is null)
                work();
            else
                turns.Run(resources(), work);
        }
        var (done, failed) = (0, 0);
        try
        {
            foreach (var path in paths)
            {
                var (lines, state, error) = ((IReadOnlyList<SpokenLine>)[], TextState.Done, (string?)null);
                var watch = new Stopwatch();
                var file = new FileInfo(path);
                try
                {
                    if (!file.Exists)
                        throw new FileNotFoundException("ファイルが見つかりません");
                    for (var heard = false; !heard;)
                    {
                        while (transcriber.UsesGpu && gpuBusy())
                        {
                            progress?.Invoke(new(done, null));
                            cancel.WaitHandle.WaitOne(GpuCheck);
                            cancel.ThrowIfCancellationRequested();
                        }
                        progress?.Invoke(new(done, 0));
                        watch.Restart();
                        transcriber.English = english?.Invoke(path) == true;
                        transcriber.Adult = adult?.Invoke(path) == true && !transcriber.English;
                        var hasSound = false;
                        Use(() => JobDisks.For(path), () => hasSound = transcriber.TakeSound(path, cancel));
                        if (!hasSound)
                            break;
                        using var give = CancellationTokenSource.CreateLinkedTokenSource(cancel);
                        using var timer = new Timer(_ =>
                        {
                            try
                            {
                                if (transcriber.UsesGpu && gpuBusy())
                                    give.Cancel();
                            }
                            catch (ObjectDisposedException)
                            {
                                // ちょうど終わった
                            }
                        }, null, GpuCheck, GpuCheck);
                        try
                        {
                            var count = done;
                            Use(() => [transcriber.UsesGpu ? JobResource.Gpu : JobResource.HeavyCpu],
                                () => lines = transcriber.Listen(part => progress?.Invoke(new(count, part)), give.Token));
                            heard = true;
                        }
                        catch (OperationCanceledException) when (!cancel.IsCancellationRequested)
                        {
                            // 生成が始まった: 終わるのを待って、やり直す
                        }
                    }
                }
                catch (Exception ex) when (ex is InvalidDataException or FileNotFoundException)
                {
                    (state, error) = (TextState.Unreadable, ex.Message);
                }
                if (file.Exists)
                    _index.Value.SaveTranscript(new(CatalogStore.PathKey(path), path, file.Length, FileWatcher.StampOf(file.LastWriteTimeUtc), state, transcriber.ModelName + (transcriber.English ? EnglishModelMark : JapaneseModelMark) + (transcriber.Adult ? AdultModelMark : ""),
                        DateTime.UtcNow, watch.Elapsed.TotalSeconds), lines);
                if (file.Exists && state == TextState.Done)
                    WriteTranscribeLog(path, file.Length, lines, watch.Elapsed, transcriber);
                if (error is not null)
                    failed++;
                done++;
                finished?.Invoke(path, error);
            }
            return new(done, failed, false);
        }
        catch (OperationCanceledException)
        {
            return new(done, failed, true);
        }
    }

    /// <summary>字幕のファイル（.srt）の文。</summary>
    /// <summary>フォルダーの下の、起こした文に言葉が全部入った行（Go のフォルダーの検索。2026-12-21）。</summary>
    public IReadOnlyList<(string Path, int StartMs, string Text)> FindSpoken(string folder, IReadOnlyList<string> words, int most) =>
        [.. _index.Value.FindSpoken(CatalogStore.PathKey(folder), [.. words.Select(w => w.ToLowerInvariant())], most).Select(h => h with { Text = SpokenRepeats.Shorten(h.Text) })];

    /// <summary>
    /// 起こした文を、再生の字幕の一覧に足すファイルに書く（一時フォルダーの「文字起こし.srt」。動画ごとに分ける）。
    /// 起こしていなければ null。動画の隣には何も書かない（2026-12-21）。
    /// </summary>
    public string? TranscriptSubtitleFile(string path)
    {
        try
        {
            if (GetTranscript(path) is not { Lines.Count: > 0 } found)
                return null;
            var all = Path.Combine(Path.GetTempPath(), "MediaShelf", "subtitles");
            if (Interlocked.Exchange(ref _subtitlesSwept, 1) == 0)
                SweepSubtitles(all);
            var key = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(CatalogStore.PathKey(path))))[..16];
            var directory = Path.Combine(all, key + SubtitleForm);
            var file = Path.Combine(directory, "文字起こし.srt");
            if (File.Exists(file) && File.GetLastWriteTimeUtc(file) > found.Info.MadeAt.ToUniversalTime())
                return file; // 起こし直していなければ、前に書いたもの
            Directory.CreateDirectory(directory);
            File.WriteAllText(file, ToSubtitles(found.Lines), new UTF8Encoding(false));
            return file;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or Microsoft.Data.Sqlite.SqliteException)
        {
            return null; // 字幕がなくても再生はする
        }
    }

    /// <summary>読むときの直し方を変えたら変える（前に書いた一時ファイルを使い回さないように）。</summary>
    private const string SubtitleForm = "-2";

    private int _subtitlesSwept;

    /// <summary>30 日使っていない字幕の一時ファイルを消す（起動して初めて字幕を書くとき 1 回）。</summary>
    private static void SweepSubtitles(string all)
    {
        if (!Directory.Exists(all))
            return;
        foreach (var directory in Directory.EnumerateDirectories(all))
        {
            try
            {
                if (Directory.GetLastWriteTimeUtc(directory) < DateTime.UtcNow.AddDays(-30) && Directory.EnumerateFiles(directory).All(f => File.GetLastAccessTimeUtc(f) < DateTime.UtcNow.AddDays(-30)))
                    Directory.Delete(directory, recursive: true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // 使っている・消せないものは残す
            }
        }
    }

    public static string ToSubtitles(IEnumerable<SpokenLine> lines)
    {
        static string Time(int ms) => TimeSpan.FromMilliseconds(ms) is var t ? string.Create(CultureInfo.InvariantCulture, $"{(int)t.TotalHours:00}:{t.Minutes:00}:{t.Seconds:00},{t.Milliseconds:000}") : "";
        var text = new StringBuilder();
        foreach (var (line, index) in lines.Select((l, i) => (l, i)))
            text.Append(CultureInfo.InvariantCulture, $"{index + 1}\r\n{Time(line.StartMs)} --> {Time(line.EndMs)}\r\n{line.Text}\r\n\r\n");
        return text.ToString();
    }

    private static void CarryTexts(CatalogStore store, IReadOnlyList<PlannedMove> moves)
    {
        var index = Path.Combine(store.DataDirectory, IndexStore.FileName);
        if (!File.Exists(index))
            return;
        try
        {
            new IndexStore(index).RelocateTexts([.. moves.Where(m => m.To.Length > 0).Select(m => (m.From, m.To))]);
        }
        catch (SqliteException)
        {
            // 引き継げなくても、読み直せば戻る（移す操作は失敗にしない）
        }
    }
}
