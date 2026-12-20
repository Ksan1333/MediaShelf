using System.IO.Compression;
using System.Text;
using System.Text.Json;

namespace MediaShelf.Reading;

/// <summary>AI 生成画像に埋め込まれた生成情報（v0.56.0。設計 §4・D11）。Source は書いた道具の見当（Stable Diffusion WebUI・ComfyUI・NovelAI）。</summary>
public sealed record AiPromptInfo(string Source, string? Prompt, string? NegativePrompt, string? Settings);

/// <summary>
/// PNG のテキストのチャンク（tEXt・zTXt・iTXt）から、AI 生成画像のプロンプトを読む（v0.56.0）。ファイルは読むだけで変えない。
/// - Stable Diffusion WebUI（A1111・Forge）: 「parameters」（プロンプト、「Negative prompt:」、「Steps: …」の設定の行）。
/// - ComfyUI: 「prompt」（ノードの JSON）。サンプラーの positive・negative がつながるノードの text を読む。
/// - NovelAI: 「Description」（プロンプト）と「Comment」（JSON。uc がネガティブ）。
/// 画像のデータ（IDAT）は読み飛ばす。大きすぎるチャンクは読まない。「容量を減らす」で PNG から作った WebP も、移しておいた記録（<see cref="WebpTexts"/>）から同じに読む。
/// </summary>
public static class AiPromptReader
{
    private static readonly byte[] Signature = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A];

    private const int MaxTextChunk = 8 * 1024 * 1024;

    /// <summary>PNG のテキストのチャンク（長さ・種類・中身）をそのまま並べて入れた、WebP の塊の名前。</summary>
    public const string WebpTexts = "PNGt";

    /// <summary>生成情報を読めるファイル（PNG と、PNG から変換した WebP）か。</summary>
    public static bool CanRead(string path) => Path.GetExtension(path).ToLowerInvariant() is ".png" or ".webp";

    /// <summary>生成情報を読む。PNG でない・情報がなければ null。</summary>
    public static AiPromptInfo? Read(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        return Read(stream);
    }

    public static AiPromptInfo? Read(Stream stream)
    {
        try
        {
            return Parse(ReadTexts(stream));
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException)
        {
            return null; // 同じ名前の項目が 2 つある・文字が壊れている JSON
        }
    }

    private static AiPromptInfo? Parse(IReadOnlyDictionary<string, string> texts)
    {
        if (texts.TryGetValue("parameters", out var parameters) && parameters.Trim().Length > 0)
            return ParseWebUi(parameters);
        if (texts.TryGetValue("prompt", out var prompt) && ParseComfy(prompt) is { } comfy)
            return comfy;
        if (texts.TryGetValue("Description", out var description) && texts.ContainsKey("Comment"))
            return ParseNovelAi(description, texts["Comment"]);
        return null;
    }

    /// <summary>PNG のテキストのチャンク（キーワード → 文字）。PNG から変換した WebP も読む。ほかの形式は空。</summary>
    public static IReadOnlyDictionary<string, string> ReadTexts(Stream stream)
    {
        var texts = new Dictionary<string, string>(StringComparer.Ordinal);
        Span<byte> head = stackalloc byte[8];
        if (!TryFill(stream, head))
            return texts;
        if (head.StartsWith("RIFF"u8))
        {
            ReadWebp(stream, texts);
            return texts;
        }
        if (head.SequenceEqual(Signature))
            ReadChunks(stream, 4, texts);
        return texts;
    }

    private static void ReadWebp(Stream stream, Dictionary<string, string> texts)
    {
        Span<byte> head = stackalloc byte[8];
        if (!TryFill(stream, head[..4]) || !head[..4].SequenceEqual("WEBP"u8))
            return;
        while (TryFill(stream, head))
        {
            var length = (uint)(head[7] << 24 | head[6] << 16 | head[5] << 8 | head[4]);
            if (Encoding.ASCII.GetString(head[..4]) == WebpTexts && length <= 4 * MaxTextChunk)
            {
                var data = new byte[length];
                if (TryFill(stream, data))
                    ReadChunks(new MemoryStream(data), 0, texts);
                return;
            }
            Skip(stream, length + (long)(length & 1));
        }
    }

    /// <param name="tail">中身の後ろの、確かめ用の数（CRC）の長さ。</param>
    private static void ReadChunks(Stream stream, int tail, Dictionary<string, string> texts)
    {
        Span<byte> head = stackalloc byte[8];
        while (TryFill(stream, head))
        {
            var length = (uint)(head[0] << 24 | head[1] << 16 | head[2] << 8 | head[3]);
            var type = Encoding.ASCII.GetString(head[4..8]);
            if (type == "IEND")
                break;
            if (type is "tEXt" or "zTXt" or "iTXt" && length <= MaxTextChunk)
            {
                var data = new byte[length];
                if (!TryFill(stream, data))
                    break;
                if (Decode(type, data) is { } text && !texts.ContainsKey(text.Key))
                    texts[text.Key] = text.Value;
                Skip(stream, tail);
            }
            else
            {
                Skip(stream, (long)length + tail);
            }
        }
    }

    /// <summary>テキストのチャンク 1 つ（キーワードと文字）。読めなければ null。</summary>
    public static (string Key, string Value)? Decode(string type, byte[] data)
    {
        var zero = Array.IndexOf(data, (byte)0);
        if (zero <= 0)
            return null;
        var key = Encoding.Latin1.GetString(data, 0, zero);
        try
        {
            switch (type)
            {
                case "tEXt":
                    return (key, TextOf(data.AsSpan(zero + 1)));
                case "zTXt":
                    return zero + 2 <= data.Length ? (key, TextOf(Inflate(data.AsSpan(zero + 2)))) : null;
                default: // iTXt: キーワード \0 圧縮の有無 圧縮方式 言語 \0 訳したキーワード \0 文字（UTF-8）
                {
                    if (zero + 3 > data.Length)
                        return null;
                    var compressed = data[zero + 1] == 1;
                    var language = Array.IndexOf(data, (byte)0, zero + 3);
                    var translated = language < 0 ? -1 : Array.IndexOf(data, (byte)0, language + 1);
                    if (translated < 0)
                        return null;
                    var body = data.AsSpan(translated + 1);
                    return (key, Encoding.UTF8.GetString(compressed ? Inflate(body) : body));
                }
            }
        }
        catch (InvalidDataException)
        {
            return null;
        }
    }

    /// <summary>tEXt は本来 Latin-1 だが、UTF-8 で書く道具が多いので、UTF-8 として正しければ UTF-8 で読む。</summary>
    private static string TextOf(ReadOnlySpan<byte> bytes)
    {
        try
        {
            return new UTF8Encoding(false, true).GetString(bytes);
        }
        catch (DecoderFallbackException)
        {
            return Encoding.Latin1.GetString(bytes);
        }
    }

    private static byte[] Inflate(ReadOnlySpan<byte> data)
    {
        using var input = new MemoryStream(data.ToArray());
        using var zlib = new ZLibStream(input, CompressionMode.Decompress);
        using var output = new MemoryStream();
        var buffer = new byte[81920];
        int read;
        while ((read = zlib.Read(buffer)) > 0)
        {
            output.Write(buffer, 0, read);
            if (output.Length > MaxTextChunk)
                throw new InvalidDataException("too large");
        }
        return output.ToArray();
    }

    // ---- Stable Diffusion WebUI ----

    /// <summary>「プロンプト\nNegative prompt: …\nSteps: 20, Sampler: …」を分ける。</summary>
    public static AiPromptInfo ParseWebUi(string parameters)
    {
        var text = parameters.Replace("\r\n", "\n").Trim();
        string? settings = null;
        var lastBreak = text.LastIndexOf('\n');
        var lastLine = lastBreak < 0 ? text : text[(lastBreak + 1)..];
        if (lastLine.StartsWith("Steps:", StringComparison.Ordinal))
        {
            settings = lastLine.Trim();
            text = lastBreak < 0 ? "" : text[..lastBreak];
        }
        string? negative = null;
        var marker = text.IndexOf("Negative prompt:", StringComparison.Ordinal);
        if (marker >= 0)
        {
            negative = text[(marker + "Negative prompt:".Length)..].Trim();
            text = text[..marker];
        }
        return new AiPromptInfo("Stable Diffusion WebUI", Empty(text), Empty(negative), Empty(settings));
    }

    // ---- ComfyUI ----

    /// <summary>ComfyUI の「prompt」（ノード ID → { class_type, inputs }）から、サンプラーにつながるプロンプトを読む。</summary>
    public static AiPromptInfo? ParseComfy(string json)
    {
        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(json);
        }
        catch (JsonException)
        {
            return null;
        }
        using (document)
        {
            if (document.RootElement.ValueKind != JsonValueKind.Object)
                return null;
            var nodes = document.RootElement.EnumerateObject()
                .Where(p => p.Value.ValueKind == JsonValueKind.Object)
                .ToDictionary(p => p.Name, p => p.Value);
            string ClassOf(JsonElement node) => node.TryGetProperty("class_type", out var c) && c.ValueKind == JsonValueKind.String ? c.GetString() ?? "" : "";
            JsonElement? Inputs(JsonElement node) => node.TryGetProperty("inputs", out var i) && i.ValueKind == JsonValueKind.Object ? i : null;

            var sampler = nodes.Values.FirstOrDefault(n => Inputs(n) is { } i && i.TryGetProperty("positive", out _));
            string? positive = null, negative = null;
            var settings = new List<string>();
            if (sampler.ValueKind == JsonValueKind.Object && Inputs(sampler) is { } inputs)
            {
                positive = TextsFrom(inputs, "positive", nodes);
                negative = TextsFrom(inputs, "negative", nodes);
                foreach (var name in new[] { "seed", "noise_seed", "steps", "cfg", "sampler_name", "scheduler", "denoise" })
                {
                    if (inputs.TryGetProperty(name, out var value) && value.ValueKind is JsonValueKind.Number or JsonValueKind.String)
                        settings.Add($"{name}: {value}");
                }
            }
            else
            {
                positive = Join(nodes.Values.Where(n => ClassOf(n).Contains("TextEncode", StringComparison.Ordinal))
                    .Select(n => Inputs(n) is { } i && i.TryGetProperty("text", out var t) && t.ValueKind == JsonValueKind.String ? t.GetString() : null));
            }
            foreach (var loader in nodes.Values.Where(n => ClassOf(n).Contains("CheckpointLoader", StringComparison.Ordinal)))
            {
                if (Inputs(loader) is { } i && i.TryGetProperty("ckpt_name", out var model) && model.ValueKind == JsonValueKind.String)
                    settings.Insert(0, $"model: {model.GetString()}");
            }
            if (positive is null && negative is null)
                return null;
            return new AiPromptInfo("ComfyUI", positive, negative, settings.Count > 0 ? string.Join(", ", settings) : null);
        }
    }

    /// <summary>入力 name がつながるノードをたどって、text を集める（条件をまとめるノードもたどる。深さは 8 まで）。</summary>
    private static string? TextsFrom(JsonElement inputs, string name, IReadOnlyDictionary<string, JsonElement> nodes)
    {
        var texts = new List<string?>();
        void Visit(JsonElement link, int depth)
        {
            if (depth > 8 || link.ValueKind != JsonValueKind.Array || link.GetArrayLength() == 0)
                return;
            var id = link[0].ValueKind == JsonValueKind.String ? link[0].GetString() : link[0].ToString();
            if (id is null || !nodes.TryGetValue(id, out var node) || !node.TryGetProperty("inputs", out var nodeInputs)
                || nodeInputs.ValueKind != JsonValueKind.Object)
                return;
            foreach (var input in nodeInputs.EnumerateObject())
            {
                if (input.Name is "text" or "text_g" or "text_l" && input.Value.ValueKind == JsonValueKind.String)
                    texts.Add(input.Value.GetString());
                else if (input.Value.ValueKind == JsonValueKind.Array && input.Name is "text" or "conditioning" or "conditioning_1" or "conditioning_2"
                    or "conditioning_to" or "conditioning_from" or "positive" or "negative")
                    Visit(input.Value, depth + 1);
            }
        }
        if (inputs.TryGetProperty(name, out var start))
            Visit(start, 0);
        return Join(texts);
    }

    // ---- NovelAI ----

    private static AiPromptInfo ParseNovelAi(string description, string comment)
    {
        string? negative = null;
        var settings = new List<string>();
        try
        {
            using var document = JsonDocument.Parse(comment);
            var root = document.RootElement;
            if (root.ValueKind == JsonValueKind.Object)
            {
                if (root.TryGetProperty("uc", out var uc) && uc.ValueKind == JsonValueKind.String)
                    negative = uc.GetString();
                foreach (var name in new[] { "steps", "scale", "seed", "sampler" })
                {
                    if (root.TryGetProperty(name, out var value) && value.ValueKind is JsonValueKind.Number or JsonValueKind.String)
                        settings.Add($"{name}: {value}");
                }
            }
        }
        catch (JsonException)
        {
        }
        return new AiPromptInfo("NovelAI", Empty(description), Empty(negative), settings.Count > 0 ? string.Join(", ", settings) : null);
    }

    private static string? Join(IEnumerable<string?> texts)
    {
        var list = texts.Select(t => t?.Trim()).Where(t => !string.IsNullOrEmpty(t)).Distinct().ToList();
        return list.Count == 0 ? null : string.Join("\n\n", list);
    }

    private static string? Empty(string? text) => string.IsNullOrWhiteSpace(text) ? null : text.Trim();

    private static bool TryFill(Stream stream, Span<byte> buffer)
    {
        var total = 0;
        while (total < buffer.Length)
        {
            var read = stream.Read(buffer[total..]);
            if (read == 0)
                return false;
            total += read;
        }
        return true;
    }

    private static void Skip(Stream stream, long count)
    {
        if (stream.CanSeek)
        {
            stream.Seek(count, SeekOrigin.Current);
            return;
        }
        var buffer = new byte[81920];
        while (count > 0)
        {
            var read = stream.Read(buffer, 0, (int)Math.Min(buffer.Length, count));
            if (read == 0)
                return;
            count -= read;
        }
    }
}
