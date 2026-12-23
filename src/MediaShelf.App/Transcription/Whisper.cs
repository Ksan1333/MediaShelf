using System.IO;
using System.IO.Compression;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using MediaShelf.App.AiTagging;
using MediaShelf.App.Services;
using MediaShelf.Data;

namespace MediaShelf.App.Transcription;

/// <summary>動画・音声の言葉を文字に起こすもの（テストでは偽物に替える）。</summary>
public interface ITranscriber
{
    string ModelName { get; }

    bool UsesGpu { get; }

    /// <summary>音を取り出す。音が入っていなければ false、読めないファイルは InvalidDataException。</summary>
    bool TakeSound(string path, CancellationToken cancel);

    /// <summary>取り出した音を文字にする。動かせなければ IOException。</summary>
    IReadOnlyList<SpokenLine> Listen(Action<double> progress, CancellationToken cancel);

    /// <summary>直前の Listen の記録（音の長さ・声と判定した所など。ファイルの名前は入れない）。transcribe.log に残す。</summary>
    string Note => "";

    /// <summary>次に聞くファイルが R18 の作品か（言葉の手がかりと書き方を変える。<see cref="AdultSpeech"/>）。</summary>
    bool Adult
    {
        get => false;
        set { }
    }

    /// <summary>次に聞くファイルを英語として起こす（ほかは日本語に決めて起こす）。</summary>
    bool English
    {
        get => false;
        set { }
    }
}

/// <summary>
/// whisper.cpp（別のプログラム）とそのモデル。押したときだけ公式の配布元から版を固定して取り、SHA-256 で確かめる。
/// NVIDIA の GPU がある PC には GPU 版と精度重視のモデル、ない PC には CPU 版と速さ重視のモデルを選ぶ。
/// </summary>
public static class WhisperTools
{
    private const string Version = "b5907";
    private const string ModelRevision = "5359861c739e955e79d9a303bcbc70fb988958b1", VoiceRevision = "9ffd54a1e1ee413ddf265af9913beaf518d1639b";

    internal const string Accurate = "ggml-large-v3-q5_0.bin", Fast = "ggml-large-v3-turbo-q5_0.bin", Voice = "ggml-silero-v6.2.0.bin";

    private static readonly AiModelFile GpuArchive = new("whisper-bin-win-cuda-12.4.0-x64.zip", 735_571_214, "34f872ce724ca1ff0a4afca481853e5ee74250f8cb22153e499f953562846039");
    private static readonly AiModelFile CpuArchive = new("whisper-bin-x64.zip", 9_168_428, "ecca07b277d943e9b9f4712856a144b857271a6b333104e511e1988e80db582b");
    private static readonly AiModelFile AccurateModel = new(Accurate, 1_081_140_203, "d75795ecff3f83b5faa89d1900604ad8c780abd5739fae406de19f23ecd98ad1");
    private static readonly AiModelFile FastModel = new(Fast, 574_041_195, "394221709cd5ad1f40c46e6031ca61bce88931e6e088c188294c6d5a55ffa7e2");
    private static readonly AiModelFile VoiceModel = new(Voice, 885_098, "2aa269b785eeb53a82983a20501ddf7c1d9c48e33ab63a41391ac6c9f7fb6987"); // 2026-12-21: 前の値は誤りで、「入れる」が必ず断っていた

    /// <summary>NVIDIA のドライバーが入っている（CUDA で動かせる）。</summary>
    public static bool HasGpu { get; } = File.Exists(Path.Combine(Environment.SystemDirectory, "nvcuda.dll"));

    public static string ProgramIn(string dataDirectory) => Path.Combine(dataDirectory, "tools", "whisper", "whisper-cli.exe");

    public static string ModelsIn(string dataDirectory) => Path.Combine(dataDirectory, "models", "whisper");

    /// <summary>取ってくるもの（プログラム・モデル・声のある所を見分けるモデル）。</summary>
    public static IReadOnlyList<AiModelFile> Files(bool gpu) => gpu ? [GpuArchive, AccurateModel, VoiceModel] : [CpuArchive, FastModel, VoiceModel];

    private static string MarkOf(string dataDirectory) => Path.Combine(dataDirectory, "tools", "whisper", "installed.txt");

    /// <summary>入っているのが GPU 版か（入っていなければ null）。</summary>
    public static bool? Installed(string dataDirectory)
    {
        try
        {
            if (!File.Exists(ProgramIn(dataDirectory)) || !File.Exists(MarkOf(dataDirectory)))
                return null;
            var gpu = File.ReadAllText(MarkOf(dataDirectory)).Contains("gpu", StringComparison.Ordinal);
            return AiTagModel.IsInstalled(ModelsIn(dataDirectory), [.. Files(gpu).Skip(1)]) ? gpu : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    public static async Task InstallAsync(HttpClient http, string dataDirectory, bool gpu, IProgress<long>? progress, CancellationToken cancel, IReadOnlyList<AiModelFile>? files = null)
    {
        files ??= Files(gpu);
        var (archive, models) = (files[0], files.Skip(1).ToList());
        var target = Path.GetDirectoryName(ProgramIn(dataDirectory))!;
        var download = Path.Combine(dataDirectory, "tools", "whisper-download");
        await AiTagModel.InstallAsync(http, ModelsIn(dataDirectory), progress, cancel, models, UrlOf).ConfigureAwait(false);
        var before = models.Sum(m => m.Size);
        try
        {
            await AiTagModel.InstallAsync(http, download, progress is null ? null : new ProgressRelay<long>(b => progress.Report(before + b)), cancel, [archive], UrlOf).ConfigureAwait(false);
            if (File.Exists(MarkOf(dataDirectory)))
                File.Delete(MarkOf(dataDirectory)); // 展開の途中で止まったら、入っていないことにする（初めて入れるときはフォルダーもないので、あるときだけ消す。2026-12-21）
            Extract(Path.Combine(download, archive.Name), target, cancel);
            await File.WriteAllTextAsync(MarkOf(dataDirectory), $"{Version} {(gpu ? "gpu" : "cpu")}", cancel).ConfigureAwait(false);
        }
        finally
        {
            if (Directory.Exists(download))
                Directory.Delete(download, recursive: true);
        }
    }

    /// <summary>要るファイルだけを、フォルダーを分けずに取り出す。</summary>
    private static void Extract(string archive, string target, CancellationToken cancel)
    {
        Directory.CreateDirectory(target);
        using var zip = ZipFile.OpenRead(archive);
        foreach (var entry in zip.Entries.Where(e => IsNeeded(e.Name)))
        {
            cancel.ThrowIfCancellationRequested();
            entry.ExtractToFile(Path.Combine(target, entry.Name), overwrite: true);
        }
        if (!File.Exists(Path.Combine(target, "whisper-cli.exe")))
            throw new InvalidDataException("配布ファイルの中に whisper-cli.exe が見つかりません");
    }

    private static bool IsNeeded(string name) => name is "whisper-cli.exe" or "whisper.dll"
        || name.EndsWith(".dll", StringComparison.OrdinalIgnoreCase)
            && (name.StartsWith("ggml", StringComparison.Ordinal) || name.StartsWith("cublas", StringComparison.Ordinal) || name.StartsWith("cudart", StringComparison.Ordinal));

    private static Uri UrlOf(AiModelFile file) => new(
        file.Name.EndsWith(".zip", StringComparison.Ordinal) ? $"https://github.com/ggml-org/whisper.cpp/releases/download/{Version}/{file.Name}"
        : file.Name == Voice ? $"https://huggingface.co/ggml-org/whisper-vad/resolve/{VoiceRevision}/{file.Name}"
        : $"https://huggingface.co/ggerganov/whisper.cpp/resolve/{ModelRevision}/{file.Name}");

    /// <summary>動かせる形にする。入っていなければ null。</summary>
    public static ITranscriber? Open(string dataDirectory) =>
        Installed(dataDirectory) is { } gpu && LibraryService.FfmpegOf(dataDirectory) is { } ffmpeg
            ? new WhisperTranscriber(ffmpeg, ProgramIn(dataDirectory), ModelsIn(dataDirectory), gpu) : null;
}

/// <summary>
/// ffmpeg で音を取り出し、whisper-cli で文字にする。whisper-cli は日本語の入ったパスを開けないことがあるので、モデルのフォルダーを作業場所にして、
/// 英数字だけの相対のパスを渡す。
/// </summary>
public sealed partial class WhisperTranscriber(string ffmpeg, string program, string models, bool gpu) : ITranscriber
{
    private const string Sound = "work.wav", Output = "work", ArgsFile = "work.args";

    public string ModelName => gpu ? "large-v3" : "large-v3-turbo";

    public bool UsesGpu => gpu;

    public string Note { get; private set; } = "";

    public bool Adult { get; set; }

    public bool English { get; set; }

    public bool TakeSound(string path, CancellationToken cancel)
    {
        var sound = Path.Combine(models, Sound);
        var (code, errors) = ToolProcess.Run(ffmpeg, ["-hide_banner", "-nostdin", "-loglevel", "error", "-y", "-i", path, "-map", "0:a:0", "-ac", "1", "-ar", "16000", "-c:a", "pcm_s16le", sound], null, null, cancel);
        if (code == 0)
            return new FileInfo(sound).Length > 16_000; // 0.5 秒より短いものは、話していない
        if (errors.Contains("matches no streams", StringComparison.Ordinal))
            return false;
        throw new InvalidDataException(errors.Split('\n').LastOrDefault() ?? "音を取り出せませんでした");
    }

    public IReadOnlyList<SpokenLine> Listen(Action<double> progress, CancellationToken cancel)
    {
        var result = Path.Combine(models, Output + ".json");
        var voice = new List<string>();
        try
        {
            File.Delete(result);
            var minutes = Math.Max(0, new FileInfo(Path.Combine(models, Sound)).Length - 44) / 32_000.0 / 60; // 16 kHz・16 bit・1 ch
            double? kept = null;
            var voices = new List<SpokenPiece>();
            var words = true;
            void Read(string line)
            {
                if (SpokenPiece.Parse(line) is { } piece)
                {
                    voices.Add(piece);
                    return;
                }
                if (ProgressPattern().Match(line) is { Success: true } match)
                    progress(Percent(match) / 100.0);
                else if (VoicePattern().Match(line) is { Success: true } said && voice.Count < 8)
                {
                    voice.Add(said.Value.Trim()); // 声と判定した区間の数・長さ（話し声を捨てていないかを、あとで確かめる）
                    kept ??= KeptShare(said.Value);
                }
            }
            var (code, errors) = Run(Arguments(gpu, adult: Adult, english: English), Read);
            if (code != 0 && !cancel.IsCancellationRequested)
            {
                // 言葉ごとの時刻を出せなければ、行の時刻だけで起こす
                words = false;
                voices.Clear();
                voice.Clear();
                (code, errors) = Run(Arguments(gpu, adult: Adult, english: English, words: false), Read);
            }
            Note = string.Create(System.Globalization.CultureInfo.InvariantCulture, $"音 {minutes:0.0} 分 | {string.Join(" | ", voice)}");
            if (code == 0 && kept < TooLittleVoice)
            {
                // 2026-12-21: 喘ぎ声・BGM の多い動画では、声の判定が音の 98% を「声ではない」と捨て、25 分のうち初めの 1 分しか文字にならなかった。
                // 残った声が少なすぎるときは、声の判定を使わずに全部を聞き直す（ふつうの会話の動画は、今までどおり判定して無音・音楽で文を作らせない）
                File.Delete(result);
                voices.Clear();
                (code, errors) = Run(Arguments(gpu, voiceOnly: false, adult: Adult, english: English, words: words), line =>
                {
                    if (ProgressPattern().Match(line) is { Success: true } match)
                        progress(Percent(match) / 100.0);
                });
                Note += " | 声が少ないので、判定なしで聞き直した";
            }
            if (Adult)
                Note += " | R18 の書き方";
            if (!words)
                Note += " | 言葉の時刻なし";
            if (code != 0 || !File.Exists(result))
                throw new IOException($"文字起こしのプログラムが {code} で終わりました: {errors.Split('\n').LastOrDefault()}");
            IReadOnlyList<SpokenLine> lines = [.. Parse(File.ReadAllBytes(result), voices).Select(l => l.Words is null ? l with { Words = "" } : l)];
            return SpokenRepeats.Shorten(Adult ? AdultSpeech.Touch(lines) : lines);
        }
        finally
        {
            File.Delete(Path.Combine(models, Sound));
            File.Delete(Path.Combine(models, ArgsFile));
            File.Delete(result);
        }

        (int Code, string Errors) Run(IReadOnlyList<string> arguments, Action<string> line)
        {
            if (arguments.All(a => System.Text.Ascii.IsValid(a)))
                return ToolProcess.Run(program, arguments, models, line, cancel);
            // 日本語の手がかりは、コマンド行では今のコードページに化けるので、引数のファイル（UTF-8）で渡す
            File.WriteAllText(Path.Combine(models, ArgsFile), AdultSpeech.ResponseFile(arguments), AdultSpeech.Utf8);
            return ToolProcess.Run(program, ["@" + ArgsFile], models, line, cancel);
        }
    }

    /// <summary>声の判定が残した声がこれより少ない（音の長さに対する割合）なら、判定なしで聞き直す。</summary>
    internal const double TooLittleVoice = 0.25;

    private static int Percent(Match match) => int.Parse(match.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture);

    /// <summary>「Reduced audio from 24286891 to 464160 samples」から、残した割合（0〜1）。ほかの行は null。</summary>
    internal static double? KeptShare(string line) =>
        ReducedPattern().Match(line) is { Success: true } match
        && long.TryParse(match.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture, out var from) && from > 0
        && long.TryParse(match.Groups[2].Value, System.Globalization.CultureInfo.InvariantCulture, out var to)
            ? (double)to / from : null;

    /// <param name="voiceOnly">声の判定（VAD）で、声の所だけを聞く。</param>
    /// <param name="adult">R18 の作品: 言葉と書き方の手がかりを渡す（前の文は混ぜず、手がかりだけを毎回使う）。</param>
    /// <param name="english">英語として起こす（右クリックの「英語で文字に起こす」）。ほかは日本語に決める。</param>
    /// <param name="words">言葉ごとの時刻も出す。</param>
    internal static IReadOnlyList<string> Arguments(bool gpu, bool voiceOnly = true, bool adult = false, bool english = false, bool words = true) =>
    [
        "--model", gpu ? WhisperTools.Accurate : WhisperTools.Fast, "--file", Sound,
        .. voiceOnly ? (string[])["--vad", "--vad-model", WhisperTools.Voice, "--vad-min-silence-duration-ms", "2000", "--vad-speech-pad-ms", "400"] : [],
        // 言葉は日本語に決め、英語の動画は 1 本ずつ選んでもらう（2026-12-22: 自動では初めの 30 秒だけで決めるので、叫び声・喘ぎ声で始まる日本語の動画を
        // 英語・韓国語と取り違え、194 本のうち 63 本が英訳やハングルになっていた）
        "--language", english ? "en" : "ja", words ? "--output-json-full" : "--output-json", "--output-file", Output, "--print-progress", "--suppress-nst",
        // 前の文を次の手がかりにしない（2026-12-21: 同じ文を 283 回繰り返したり、初めの 1〜2 分のあとは何も出なくなったりしていた）。
        // R18 は手がかりだけを毎回使う: 手がかりを --max-context より長くしておくと、その枠が手がかりで埋まり、前の文は入らない（whisper.cpp b5907 の whisper_full_with_state）
        .. adult ? (string[])["--max-context", AdultSpeech.PromptTokens.ToString(System.Globalization.CultureInfo.InvariantCulture), "--carry-initial-prompt", "--prompt", AdultSpeech.Prompt]
            : ["--max-context", "0"],
        // 言葉ごとの時刻（2026-12-24: 行の始まりは前の行の終わりなので、間があると字幕が声より何秒も早く出た）。flash attention とは一緒に使えない
        .. words ? (string[])["--dtw", gpu ? "large.v3" : "large.v3.turbo", "--no-flash-attn"] : [],
        // 声の区切り（上の voiceOnly。2026-12-21）: whisper.cpp の初期値（0.1 秒の無音で切り、前後に 0.03 秒）では話し声が細かくちぎれる。
        // faster-whisper の初期値と同じく、2 秒の無音で区切り、前後に 0.4 秒足す
        "--threads", (gpu ? 4 : Math.Max(1, Environment.ProcessorCount / 2)).ToString(System.Globalization.CultureInfo.InvariantCulture),
    ];

    /// <summary>whisper-cli の JSON を読む（文字の途中で切れたバイトが入ることがあるので、置き換えて読む）。</summary>
    internal static IReadOnlyList<SpokenLine> Parse(byte[] json, IReadOnlyList<SpokenPiece>? voices = null)
    {
        try
        {
            using var document = JsonDocument.Parse(Encoding.UTF8.GetString(json));
            var lines = new List<SpokenLine>();
            foreach (var part in document.RootElement.GetProperty("transcription").EnumerateArray())
            {
                var text = part.GetProperty("text").GetString()!.Replace("\uFFFD", "", StringComparison.Ordinal).Trim();
                var offsets = part.GetProperty("offsets");
                if (text.Length > 0)
                    lines.Add(SpokenWords.Place(new(offsets.GetProperty("from").GetInt32(), offsets.GetProperty("to").GetInt32(), text), part, voices ?? []));
            }
            return SpokenWords.Tidy(lines);
        }
        catch (Exception ex) when (ex is JsonException or KeyNotFoundException or InvalidOperationException or FormatException)
        {
            throw new IOException("文字起こしの結果を読めませんでした", ex);
        }
    }

    [GeneratedRegex(@"progress\s*=\s*(\d+)%")]
    private static partial Regex ProgressPattern();

    [GeneratedRegex(@"Reduced audio from (\d+) to (\d+) samples")]
    private static partial Regex ReducedPattern();

    [GeneratedRegex(@"(Final speech segments after filtering|detected \d+ speech segments|total duration of speech segments|Reduced audio from).*")]
    private static partial Regex VoicePattern();
}
