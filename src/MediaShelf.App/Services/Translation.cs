using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace MediaShelf.App.Services;

/// <summary>
/// 翻訳辞書（v0.26.0）: 設定に 1 行ずつ「元 = 訳」で書く。名前の中の「元」を「訳」に置き換える（長いものから。大文字小文字は区別しない）。
/// AI より先に当てるので、決まった訳（作品名・作者名など）をそろえられる。
/// </summary>
public sealed class TranslationDictionary
{
    private readonly List<(string From, string To)> _entries;

    private TranslationDictionary(List<(string From, string To)> entries, IReadOnlyList<string> warnings)
    {
        _entries = entries;
        Warnings = warnings;
    }

    public static TranslationDictionary Empty { get; } = new([], []);

    public IReadOnlyList<(string From, string To)> Entries => _entries;

    /// <summary>読めなかった行など（行番号つき）。読めない行は使わない。</summary>
    public IReadOnlyList<string> Warnings { get; }

    public static TranslationDictionary Parse(string? text)
    {
        var entries = new List<(string From, string To)>();
        var warnings = new List<string>();
        var seen = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var lines = (text ?? "").Replace("\r\n", "\n").Split('\n');
        for (var i = 0; i < lines.Length; i++)
        {
            var line = lines[i].Trim();
            var number = i + 1;
            if (line.Length == 0 || line.StartsWith('#'))
                continue;
            // 全角の「＝」も区切りとして読む（打ち間違いが多いので）
            var equal = line.IndexOfAny(['=', '＝']);
            if (equal < 0)
            {
                warnings.Add($"{number} 行目: 「=」がありません（「元 = 訳」の形で書きます）");
                continue;
            }
            var from = line[..equal].Trim();
            var to = line[(equal + 1)..].Trim();
            if (from.Length == 0)
            {
                warnings.Add($"{number} 行目: 「=」の左（元の言葉）が空です");
                continue;
            }
            if (to.IndexOfAny(['=', '＝']) >= 0)
                warnings.Add($"{number} 行目: 「=」が 2 つ以上あります（最初の「=」で分けました）");
            if (to.Length == 0)
                warnings.Add($"{number} 行目: 「{from}」の訳が空です（その言葉を名前から消します）");
            if (to.IndexOfAny(['\\', '/', ':', '*', '?', '"', '<', '>', '|']) >= 0)
                warnings.Add($"{number} 行目: 訳にファイル名に使えない文字があります（その名前は要相談になります）");
            if (seen.TryGetValue(from, out var first))
            {
                warnings.Add($"{number} 行目: 「{from}」は {first} 行目にもあります（あとの行を使いません）");
                continue;
            }
            seen[from] = number;
            entries.Add((from, to));
        }
        entries.Sort((a, b) => b.From.Length.CompareTo(a.From.Length));
        return new(entries, warnings);
    }

    /// <summary>辞書の言葉を置き換える（置き換えたものは、ほかの言葉で置き換えなおさない）。</summary>
    public string Apply(string text)
    {
        if (_entries.Count == 0 || text.Length == 0)
            return text;
        var result = new StringBuilder();
        var i = 0;
        while (i < text.Length)
        {
            var hit = _entries.FirstOrDefault(e => i + e.From.Length <= text.Length
                && string.Compare(text, i, e.From, 0, e.From.Length, StringComparison.OrdinalIgnoreCase) == 0);
            if (hit.From is null)
            {
                result.Append(text[i]);
                i++;
                continue;
            }
            result.Append(hit.To);
            i += hit.From.Length;
        }
        return result.ToString();
    }
}

/// <summary>外国語の名前の見分け方（v0.26.0）。</summary>
public static partial class ForeignText
{
    /// <summary>
    /// 訳す対象か: かな（ひらがな・カタカナ）を含まず、ラテン文字の 3 文字以上の語・ハングル・キリル文字などを含む名前。
    /// 「架空のRPG」のように、かなのある日本語の名前は訳さない。漢字だけの名前は日本語と中国語を見分けられないので訳さない。
    /// </summary>
    public static bool IsForeign(string text) =>
        !Kana().IsMatch(text) && (LatinWord().IsMatch(text) || OtherScript().IsMatch(text));

    [GeneratedRegex(@"[ぁ-ゟァ-ヺーｦ-ﾟ]")]
    private static partial Regex Kana();

    // 3 文字以上のラテン文字の語（「v1」「ep」などの短い記号は数えない）
    [GeneratedRegex(@"[A-Za-zÀ-ɏ]{3,}")]
    private static partial Regex LatinWord();

    // ハングル・キリル・ギリシャ・タイ・アラビア・ヘブライ文字
    [GeneratedRegex(@"[가-힯ᄀ-ᇿЀ-ӿͰ-Ͽ฀-๿؀-ۿ֐-׿]")]
    private static partial Regex OtherScript();
}

/// <summary>名前のタイトルを訳す（辞書 → 覚えている AI の訳）。訳せないものは元のまま。</summary>
public sealed class TitleTranslator(TranslationDictionary dictionary, IReadOnlyDictionary<string, string> remembered)
{
    public TranslationDictionary Dictionary => dictionary;

    /// <summary>訳した題（変わらなければ null）。</summary>
    public string? Translate(string title)
    {
        var text = dictionary.Apply(title);
        if (ForeignText.IsForeign(text) && remembered.TryGetValue(text, out var translated))
            text = translated;
        text = text.Trim();
        return text.Length == 0 || string.Equals(text, title, StringComparison.Ordinal) ? null : text;
    }

    /// <summary>AI に渡す文字（辞書を当ててもまだ外国語で、まだ覚えていないもの）。なければ null。</summary>
    public string? PendingSource(string title)
    {
        var text = dictionary.Apply(title);
        return ForeignText.IsForeign(text) && !remembered.ContainsKey(text) ? text : null;
    }
}

/// <summary>ローカル AI の種類（どちらも利用者の PC で動かすサーバー）。</summary>
public enum LocalAiKind
{
    /// <summary>Ollama（既定 http://localhost:11434。/api/chat）。</summary>
    Ollama,
    /// <summary>LM Studio（既定 http://localhost:1234。OpenAI 互換の /v1/chat/completions）。</summary>
    LmStudio,
}

/// <summary>
/// ローカル AI での翻訳（v0.26.0。2026-10-29 ユーザー希望）。名前を PC の外に出さないため、つなぎ先は
/// この PC（localhost・127.0.0.1・::1）だけにする。外部の翻訳サービスには送らない。
/// </summary>
public sealed partial class LocalAiTranslator(HttpClient http, LocalAiKind kind, string url, string model)
{
    public const string Prompt =
        "You translate titles of media files into natural Japanese. " +
        "Reply with only the translated title on one line, without quotes, notes or explanations. " +
        "Keep proper nouns that have no common Japanese form, IDs, numbers, version strings and bracketed tags as they are.";

    public static string DefaultUrl(LocalAiKind kind) => kind == LocalAiKind.Ollama ? "http://localhost:11434" : "http://localhost:1234";

    public string Engine => $"{(kind == LocalAiKind.Ollama ? "Ollama" : "LM Studio")}: {model}";

    /// <summary>つなぎ先を確かめる（使えるなら null、使えなければ理由）。</summary>
    public static string? ValidateEndpoint(string url)
    {
        if (!Uri.TryCreate(url.Trim(), UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https"))
            return "http://localhost:11434 のような URL を入れてください";
        var local = uri.IsLoopback || (IPAddress.TryParse(uri.Host.Trim('[', ']'), out var address) && IPAddress.IsLoopback(address));
        return local ? null : "名前を PC の外に送らないため、この PC（localhost・127.0.0.1）のサーバーだけにつなぎます";
    }

    private Uri Endpoint(string path)
    {
        if (ValidateEndpoint(url) is { } error)
            throw new LocalAiException(error);
        return new Uri(new Uri(url.Trim().TrimEnd('/') + "/"), path);
    }

    /// <summary>サーバーにあるモデルの名前。</summary>
    public async Task<IReadOnlyList<string>> ListModelsAsync(CancellationToken cancellationToken = default)
    {
        var json = await GetJsonAsync(Endpoint(kind == LocalAiKind.Ollama ? "api/tags" : "v1/models"), cancellationToken);
        var list = kind == LocalAiKind.Ollama ? json?["models"]?.AsArray().Select(m => m?["name"]?.GetValue<string>())
            : json?["data"]?.AsArray().Select(m => m?["id"]?.GetValue<string>());
        return list?.OfType<string>().ToList() ?? [];
    }

    /// <summary>1 つの名前を訳す。返事の 1 行目を、前後の引用符を外して返す。</summary>
    public async Task<string> TranslateAsync(string text, CancellationToken cancellationToken = default)
    {
        if (model.Trim().Length == 0)
            throw new LocalAiException("モデルを選んでください");
        JsonArray Messages() => [new JsonObject { ["role"] = "system", ["content"] = Prompt }, new JsonObject { ["role"] = "user", ["content"] = text }];
        JsonNode? reply;
        if (kind == LocalAiKind.Ollama)
        {
            var body = new JsonObject { ["model"] = model, ["messages"] = Messages(), ["stream"] = false, ["options"] = new JsonObject { ["temperature"] = 0 } };
            reply = (await PostJsonAsync(Endpoint("api/chat"), body, cancellationToken))?["message"]?["content"];
        }
        else
        {
            var body = new JsonObject { ["model"] = model, ["messages"] = Messages(), ["temperature"] = 0 };
            reply = (await PostJsonAsync(Endpoint("v1/chat/completions"), body, cancellationToken))?["choices"]?[0]?["message"]?["content"];
        }
        var answer = Clean(reply?.GetValue<string>() ?? "");
        return answer.Length > 0 ? answer : throw new LocalAiException("AI の返事が空でした");
    }

    /// <summary>返事を名前に使える形にする（考えの部分・引用符・2 行目以降を除く。長すぎるものは切る）。</summary>
    public static string Clean(string reply)
    {
        reply = ThinkBlock().Replace(reply, "");
        var line = reply.Split('\n').Select(l => l.Trim()).FirstOrDefault(l => l.Length > 0) ?? "";
        line = line.Trim('"', '\'', '「', '」', '『', '』', '“', '”', '`', ' ', '　');
        return line.Length > 200 ? line[..200].Trim() : line;
    }

    private async Task<JsonNode?> GetJsonAsync(Uri uri, CancellationToken cancellationToken)
    {
        try
        {
            using var response = await http.GetAsync(uri, cancellationToken);
            return await ReadAsync(response, cancellationToken);
        }
        catch (HttpRequestException ex)
        {
            throw new LocalAiException($"AI のサーバーにつなげません（起動しているか確かめてください）: {ex.Message}");
        }
    }

    private async Task<JsonNode?> PostJsonAsync(Uri uri, JsonObject body, CancellationToken cancellationToken)
    {
        try
        {
            using var response = await http.PostAsJsonAsync(uri, body, cancellationToken);
            return await ReadAsync(response, cancellationToken);
        }
        catch (HttpRequestException ex)
        {
            throw new LocalAiException($"AI のサーバーにつなげません（起動しているか確かめてください）: {ex.Message}");
        }
        catch (TaskCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new LocalAiException("AI の返事が時間内に来ませんでした");
        }
    }

    private static async Task<JsonNode?> ReadAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        if (!response.IsSuccessStatusCode)
            throw new LocalAiException($"AI のサーバーがエラーを返しました（{(int)response.StatusCode}）");
        try
        {
            return JsonNode.Parse(await response.Content.ReadAsStringAsync(cancellationToken));
        }
        catch (System.Text.Json.JsonException)
        {
            throw new LocalAiException("AI のサーバーの返事を読めませんでした（種類が合っているか確かめてください）");
        }
    }

    // 考える型のモデルが返す <think>…</think>
    [GeneratedRegex(@"<think>.*?</think>", RegexOptions.Singleline | RegexOptions.IgnoreCase)]
    private static partial Regex ThinkBlock();
}

public sealed class LocalAiException(string message) : Exception(message);
