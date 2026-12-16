using MediaShelf.Creating;

namespace MediaShelf.App.Create;

/// <summary>プロンプト（カンマ区切りのタグ）の足し引きと、LoRA のトリガー語の取り出し（Kiln の triggers.ts と同じ決まり）。</summary>
public static class PromptText
{
    public static List<string> Tags(string text)
    {
        var tags = new List<string>();
        foreach (var tag in text.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
            if (!tags.Contains(tag, StringComparer.OrdinalIgnoreCase))
                tags.Add(tag);
        return tags;
    }

    /// <summary>足りないタグを先頭に足す。</summary>
    public static string Add(string body, IEnumerable<string> tags)
    {
        var have = Tags(body);
        string[] missing = [.. tags.Where(t => !have.Contains(t, StringComparer.OrdinalIgnoreCase))];
        return missing.Length == 0 ? body : body.Trim().Length > 0 ? string.Join(", ", missing) + ", " + body : string.Join(", ", missing);
    }

    public static string Remove(string body, IReadOnlyCollection<string> tags) =>
        tags.Count == 0 ? body : string.Join(",", body.Split(',').Where(t => !tags.Contains(t.Trim(), StringComparer.OrdinalIgnoreCase))).TrimStart();

    /// <summary>LoRA を使うと入れる語。配布元のトリガー語は 1 つ目の最初のタグだけ（残りは見た目・服装なので、全部は入れない）と、セットで入れる語。</summary>
    public static List<string> Heads(IReadOnlyList<string> triggers, string words)
    {
        var main = triggers.Select(Tags).FirstOrDefault(t => t.Count > 0)?[0];
        return Tags(main is null ? words : main + "," + words);
    }

    /// <summary>ベースモデルと構図に合う大きさ（生成エンジンの BaseModel::resolution と同じ）。</summary>
    public static (int Width, int Height) Size(string baseModel, string orientation)
    {
        var (along, across, square) = baseModel == "sd15" ? (768, 512, 512) : (1216, 832, 1024);
        return orientation switch { "portrait" => (across, along), "landscape" => (along, across), _ => (square, square) };
    }

    /// <summary>もとの画像の縦横比で、生成する大きさを決める（8 の倍数。合う画素数の 0.6〜1.5 倍ならそのまま）。</summary>
    public static (int Width, int Height) FitToImage(int width, int height, (int Width, int Height) best)
    {
        if (width <= 0 || height <= 0)
            return best;
        double target = (double)best.Width * best.Height, pixels = (double)width * height;
        var scale = pixels >= target * 0.6 && pixels <= target * 1.5 ? 1 : Math.Sqrt(target / pixels);
        int Round(double v) => Math.Max(64, (int)Math.Round(v * scale / 8, MidpointRounding.AwayFromZero) * 8);
        return (Round(width), Round(height));
    }
}
