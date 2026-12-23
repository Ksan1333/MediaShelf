using System.Text.RegularExpressions;

namespace MediaShelf.Collecting;

/// <summary>robots.txt の決まり（すべての自動の読み取りに向けたものと、MediaShelf に向けたもの）。長く一致した行を使い、同じ長さなら許すほう。</summary>
public sealed class RobotsRules
{
    private readonly List<(bool Allow, string Path)> _rules = [];

    public static RobotsRules Parse(string text)
    {
        var (all, own) = (new RobotsRules(), new RobotsRules());
        var (toAll, toOwn, inRules, hasOwn) = (false, false, false, false);
        foreach (var raw in text.Split('\n'))
        {
            var line = raw.Split('#')[0].Trim();
            if (line.IndexOf(':') is not (> 0 and var at)) continue;
            var (key, value) = (line[..at].Trim().ToLowerInvariant(), line[(at + 1)..].Trim());
            if (key == "user-agent")
            {
                if (inRules) (toAll, toOwn, inRules) = (false, false, false);
                toAll |= value == "*";
                toOwn |= value.Equals("MediaShelf", StringComparison.OrdinalIgnoreCase);
                hasOwn |= toOwn;
            }
            else if (key is "allow" or "disallow")
            {
                inRules = true;
                if (value.Length == 0) continue;
                if (toAll) all._rules.Add((key == "allow", value));
                if (toOwn) own._rules.Add((key == "allow", value));
            }
        }
        return hasOwn ? own : all;
    }

    public bool Allows(Uri url)
    {
        var hit = _rules.Where(r => Matches(r.Path, url.PathAndQuery)).OrderByDescending(r => r.Path.Length).ThenByDescending(r => r.Allow).ToList();
        return hit.Count == 0 || hit[0].Allow;
    }

    private static bool Matches(string rule, string path) => !rule.Contains('*') && !rule.EndsWith('$') ? path.StartsWith(rule, StringComparison.Ordinal)
        : Regex.IsMatch(path, "^" + Regex.Escape(rule.TrimEnd('$')).Replace(@"\*", ".*") + (rule.EndsWith('$') ? "$" : ""), RegexOptions.NonBacktracking);
}
