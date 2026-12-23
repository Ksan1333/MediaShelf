using System.Net;
using System.Text;

namespace MediaShelf.Collecting;

/// <summary>HTML の木の 1 つ（文字なら Tag は空）。</summary>
internal sealed class HtmlNode(string tag, HtmlNode? parent)
{
    public string Tag { get; } = tag;
    public HtmlNode? Parent { get; } = parent;
    public string Text { get; init; } = "";
    public Dictionary<string, string> Attributes { get; } = new(StringComparer.OrdinalIgnoreCase);
    public List<HtmlNode> Children { get; } = [];

    public string this[string name] => Attributes.GetValueOrDefault(name, "");

    public bool Has(string name) => Attributes.ContainsKey(name);

    public IEnumerable<HtmlNode> Below()
    {
        foreach (var child in Children)
        {
            yield return child;
            foreach (var node in child.Below()) yield return node;
        }
    }

    public string AllText()
    {
        var text = new StringBuilder(Text);
        foreach (var node in Below()) text.Append(node.Text);
        return text.ToString();
    }
}

/// <summary>ページの本文を取り出すための、小さな HTML の読み取り。崩れた HTML でも、読めた所までの木を返す。スクリプトは中身も読まない。</summary>
internal static class MiniHtml
{
    private static readonly HashSet<string> Alone = ["area", "base", "br", "col", "embed", "hr", "img", "input", "link", "meta", "param", "source", "track", "wbr"];
    private static readonly HashSet<string> Raw = ["script", "style", "noscript", "template", "textarea"];

    /// <summary>これより深い所は、浅い所に並べる（わざと深くしたページで止まらないように）。</summary>
    private const int Deepest = 150;

    /// <summary>閉じるタグを省いてよいもの：始まったら、前の同じ仲間を閉じる（右の親まで）。</summary>
    private static readonly Dictionary<string, (string[] Closes, string[] Until)> Implied = new()
    {
        ["li"] = (["li"], ["ul", "ol"]),
        ["dt"] = (["dt", "dd"], ["dl"]), ["dd"] = (["dt", "dd"], ["dl"]),
        ["tr"] = (["tr"], ["table"]), ["td"] = (["td", "th"], ["tr", "table"]), ["th"] = (["td", "th"], ["tr", "table"]),
    };

    public static HtmlNode Parse(string html)
    {
        var root = new HtmlNode("root", null);
        var (at, now, depth) = (0, root, 0);
        while (at < html.Length)
        {
            var open = html.IndexOf('<', at);
            if (open < 0 || open + 1 >= html.Length) open = html.Length;
            if (open > at) now.Children.Add(new HtmlNode("", now) { Text = WebUtility.HtmlDecode(html[at..open]) });
            if (open == html.Length) break;
            var next = html[open + 1];
            if (next == '!' || next == '?')
            {
                var end = html.AsSpan(open).StartsWith("<!--") ? html.IndexOf("-->", open + 4, StringComparison.Ordinal) is >= 0 and var c ? c + 3 : -1 : html.IndexOf('>', open) + 1;
                if (end <= 0) break;
                at = end;
            }
            else if (next == '/')
            {
                var end = html.IndexOf('>', open);
                if (end < 0) break;
                var name = html[(open + 2)..end].Trim().ToLowerInvariant();
                for (var (node, up) = (now, 1); node.Parent is { } parent; node = parent, up++)
                    if (node.Tag == name) { (now, depth) = (parent, depth - up); break; }
                at = end + 1;
            }
            else if (!char.IsAsciiLetter(next))
            {
                now.Children.Add(new HtmlNode("", now) { Text = "<" });
                at = open + 1;
            }
            else
            {
                at = ReadTag(html, open + 1, out var name, out var attributes, out var closed);
                if (Implied.TryGetValue(name, out var rule))
                    for (var (node, up) = (now, 1); node.Parent is { } parent && !rule.Until.Contains(node.Tag); node = parent, up++)
                        if (rule.Closes.Contains(node.Tag)) { (now, depth) = (parent, depth - up); break; }
                var made = new HtmlNode(name, now);
                foreach (var (key, value) in attributes) made.Attributes.TryAdd(key, value);
                now.Children.Add(made);
                if (Raw.Contains(name))
                {
                    var end = html.IndexOf("</" + name, at, StringComparison.OrdinalIgnoreCase);
                    at = end < 0 || html.IndexOf('>', end) is var close && close < 0 ? html.Length : close + 1;
                }
                else if (!closed && !Alone.Contains(name) && depth < Deepest)
                    (now, depth) = (made, depth + 1);
            }
        }
        return root;
    }

    /// <summary>開くタグを読み、そのあとの場所を返す。</summary>
    private static int ReadTag(string html, int at, out string name, out List<(string, string)> attributes, out bool closed)
    {
        int Skip(int from, Func<char, bool> while_) { while (from < html.Length && while_(html[from])) from++; return from; }

        var end = Skip(at, c => c is not ('>' or '/') && !char.IsWhiteSpace(c));
        name = html[at..end].ToLowerInvariant();
        (attributes, closed) = ([], false);
        for (at = end; at < html.Length;)
        {
            at = Skip(at, char.IsWhiteSpace);
            if (at >= html.Length) break;
            if (html[at] == '>') return at + 1;
            if (html[at] == '/') { closed = at + 1 < html.Length && html[at + 1] == '>'; at++; continue; }
            end = Skip(at + 1, c => c is not ('>' or '/' or '=') && !char.IsWhiteSpace(c));
            var (key, value) = (html[at..end], "");
            at = Skip(end, char.IsWhiteSpace);
            if (at < html.Length && html[at] == '=')
            {
                at = Skip(at + 1, char.IsWhiteSpace);
                if (at < html.Length && html[at] is ('"' or '\''))
                {
                    end = html.IndexOf(html[at], at + 1);
                    if (end < 0) return html.Length;
                    value = html[(at + 1)..end];
                    at = end + 1;
                }
                else
                {
                    end = Skip(at, c => c != '>' && !char.IsWhiteSpace(c));
                    value = html[at..end];
                    at = end;
                }
            }
            attributes.Add((key, WebUtility.HtmlDecode(value)));
        }
        return html.Length;
    }
}
