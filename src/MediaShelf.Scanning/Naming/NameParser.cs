using System.Globalization;
using System.Text.RegularExpressions;
using MediaShelf.Core.Catalog;
using MediaShelf.Core.Model;

namespace MediaShelf.Scanning.Naming;

/// <summary>組み込みパターンの説明（設定画面・判定根拠の表示用）。</summary>
public sealed record PatternInfo(string Id, string Name, string Example);

/// <summary>
/// ユーザー定義のパターン。名前付きグループ（title / author / circle / date / id / episode / volume / version / tag）で値を取り出す。
/// </summary>
public sealed record UserPattern(string Id, string Name, string Regex, bool Enabled = true);

/// <summary>名前の読み取り結果。Title は表示用（作者・日付・ID・解像度など、別の欄に出す部分を除いたもの）。</summary>
public sealed record ParsedName(string Title, IReadOnlyList<NameFact> Facts);

/// <summary>
/// パターン辞書（§2.3 P1〜P22、§2.4）。作品の名前と親フォルダーの名前から、作者・日付・ID・話数などの候補を読み取る。
/// 値は「自動検出値」。表示用タイトルからは、読み取った作者・日付（P5 P7 P8 P9）・外部 ID（P11〜P14）・解像度（P10）を除く（ユーザー指定 2026-10-29）。
/// 話数・版数・重複の接尾辞・原作の接頭辞は作品を見分けるのに要るので残す。パターンは個別に無効にできる。
/// P1（並び順）・P21（年齢区分）・P22（複数ツリー）は作品の値を作らない（P1 は <see cref="ParseOrderedFolder"/>、P21 は P1-3 のフォルダー設定で扱う）。
/// </summary>
public sealed partial class NameParser
{
    /// <summary>ユーザー定義の正規表現が長く止まらないようにする。</summary>
    private static readonly TimeSpan UserRegexTimeout = TimeSpan.FromMilliseconds(50);

    public static IReadOnlyList<PatternInfo> Builtins { get; } =
    [
        new("P1", "番号_名前（並び順）", "30_manga"),
        new("P2", "@フォルダー（特別フォルダー）", "@bought"),
        new("P3", "原作^ 接頭辞", "Touhou^ タイトル"),
        new("P4", "@分類^値 フォルダー", "@ジャンル^ほのぼの"),
        new("P5", "作者; タイトル", "作者名; 作品名"),
        new("P6", "作者 (サークル) フォルダー", "作者名 (サークル名)"),
        new("P7", "YYYYMM タイトル（発行年月）", "201809 作品名"),
        new("P8", "YYYYMMDD - タイトル（投稿日）", "20230819-動画タイトル"),
        new("P9", "サークル__[ID]__タイトル(MMDDYY)", "サークル__[A123]__題(010224)"),
        new("P10", "解像度（タイトルから除く）", "_1080p / 4k60fps"),
        new("P11", "[ID] [Source]", "… [abcDEF12345] [YouTube]"),
        new("P12", "品番", "ABC-123"),
        new("P13", "ニコニコ ID", "(sm12345678)"),
        new("P14", "DLsite 作品 ID", "RJ01234567"),
        new("P15", "版数・体験版", "ver1.4.1 / 体験版"),
        new("P16", "話・巻", "#1 / ep1 / 第2巻 / 前編 / - 01"),
        new("P17", "番号 カテゴリ フォルダー", "11 音楽"),
        new("P18", "カメラ連番（撮影日時）", "20240101_120000_1"),
        new("P19", "重複の接尾辞", "名前 (1)"),
        new("P20", "タグの表記揺れ（大文字小文字・全角半角）", "Touhou^ / touhou^"),
        new("P21", "一般/成人のツリー分離（フォルダー設定で扱う）", "@KSAN / @KX"),
        new("P22", "同じ媒体が複数ツリーに分散（共通の一覧で扱う）", ""),
    ];

    private readonly HashSet<string> _disabled;
    private readonly List<(UserPattern Pattern, Regex Regex)> _userPatterns = [];

    public NameParser(IEnumerable<string>? disabledPatterns = null, IEnumerable<UserPattern>? userPatterns = null)
    {
        _disabled = new HashSet<string>(disabledPatterns ?? [], StringComparer.OrdinalIgnoreCase);
        foreach (var pattern in userPatterns ?? [])
        {
            if (pattern.Enabled && TryCompile(pattern.Regex, out var regex, out _))
                _userPatterns.Add((pattern, regex!));
        }
    }

    /// <summary>ユーザー定義の正規表現を検査する（登録前に使う）。</summary>
    public static bool TryCompile(string pattern, out Regex? regex, out string? error)
    {
        try
        {
            regex = new Regex(pattern, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, UserRegexTimeout);
            error = null;
            return true;
        }
        catch (ArgumentException ex)
        {
            regex = null;
            error = ex.Message;
            return false;
        }
    }

    private bool On(string id) => !_disabled.Contains(id);

    /// <summary>作品を読み取る。relativePath はルートからの相対パス（ファイル作品は拡張子付き）。</summary>
    public ParsedName Parse(string relativePath, WorkUnit unit)
    {
        var segments = relativePath.Split('\\', StringSplitOptions.RemoveEmptyEntries);
        var name = segments.Length == 0 ? "" : unit == WorkUnit.File ? Path.GetFileNameWithoutExtension(segments[^1]) : segments[^1];
        var facts = new FactCollector(normalizeTags: On("P20"));

        for (var i = 0; i < segments.Length - 1; i++)
            ParseAncestor(segments[i], isParent: i == segments.Length - 2, facts);

        // ユーザー定義を先に読む（同じ値なら判定根拠はユーザー定義になる。タイトルもユーザー定義を優先）
        string? userTitle = null;
        foreach (var (pattern, regex) in _userPatterns)
            userTitle = ApplyUserPattern(pattern, regex, name, facts) ?? userTitle;
        var title = userTitle ?? ParseName(name, facts);
        if (userTitle is not null)
            ParseName(name, facts);

        return new ParsedName(title.Length > 0 ? title : name, facts.Facts);
    }

    /// <summary>P1: 「30_manga」→ (30, "manga")。並び順のヒントと、数字を除いた表示名。</summary>
    public static (int Order, string Name)? ParseOrderedFolder(string folderName) =>
        OrderedFolder().Match(folderName) is { Success: true } m
            ? (int.Parse(m.Groups["n"].Value, CultureInfo.InvariantCulture), m.Groups["name"].Value)
            : null;

    /// <summary>P20: タグの比較キー（全角半角・大文字小文字・前後の空白を揃える）。</summary>
    public static string TagKey(string tag) => TagNames.Key(tag);

    private void ParseAncestor(string folder, bool isParent, FactCollector facts)
    {
        if (On("P4") && AxisFolder().Match(folder) is { Success: true } axis)
        {
            facts.AddTag(axis.Groups["axis"].Value, axis.Groups["value"].Value, "P4");
            return;
        }
        if (On("P2") && SpecialFolder().Match(folder) is { Success: true } special)
        {
            facts.AddTag("フォルダー", special.Groups["name"].Value, "P2");
            return;
        }
        if (On("P17") && CategoryFolder().Match(folder) is { Success: true } category)
            facts.AddTag("カテゴリ", category.Groups["cat"].Value, "P17");
        if (isParent && On("P6") && AuthorCircleFolder().Match(folder) is { Success: true } author
            && !author.Groups["circle"].Value.All(char.IsAsciiDigit))
        {
            facts.Add(NameFields.Author, author.Groups["author"].Value, "P6");
            facts.Add(NameFields.Circle, author.Groups["circle"].Value, "P6");
        }
    }

    /// <summary>作品自体の名前を読む。戻り値は表示用タイトル。</summary>
    private string ParseName(string name, FactCollector facts)
    {
        var title = name;

        if (On("P18") && CameraName().Match(name) is { Success: true } camera
            && DateTime.TryParseExact(camera.Groups["d"].Value + camera.Groups["t"].Value, "yyyyMMddHHmmss",
                CultureInfo.InvariantCulture, DateTimeStyles.None, out var shot))
        {
            facts.Add(NameFields.ShotAt, shot.ToString("yyyy-MM-ddTHH:mm:ss", CultureInfo.InvariantCulture), "P18");
            facts.Add(NameFields.Burst, camera.Groups["d"].Value + "_" + camera.Groups["t"].Value, "P18");
            return title;
        }

        if (On("P19"))
        {
            if (DuplicateNumber().Match(name) is { Success: true } dup)
                facts.Add(NameFields.DuplicateOf, dup.Groups["base"].Value, "P19");
            else if (DuplicateTwitter().Match(name) is { Success: true } tw)
                facts.Add(NameFields.DuplicateOf, Path.GetFileNameWithoutExtension(tw.Groups["base"].Value), "P19");
        }

        if (On("P9") && CircleIdTitle().Match(name) is { Success: true } p9)
        {
            facts.Add(NameFields.Author, p9.Groups["author"].Value, "P9");
            facts.Add(NameFields.ExternalId, "id:" + p9.Groups["id"].Value, "P9");
            if (TryDate(p9.Groups["date"].Value, "MMddyy", out var date))
                facts.Add(NameFields.Date, date, "P9");
            title = p9.Groups["title"].Value;
        }

        if (On("P3") && SourcePrefix().Match(name) is { Success: true } p3)
            facts.AddTag("原作", p3.Groups["src"].Value, "P3");

        if (On("P5") && AuthorSemicolon().Match(name) is { Success: true } p5)
        {
            facts.Add(NameFields.Author, p5.Groups["author"].Value, "P5");
            title = StripPrefix(title, name[..(p5.Index + p5.Length - 1)]);
        }

        if (On("P8"))
        {
            if (AuthorDateTitle().Match(name) is { Success: true } p8a && TryDate(p8a.Groups["d"].Value, "yyyyMMdd", out var d1))
            {
                facts.Add(NameFields.Author, p8a.Groups["author"].Value, "P8");
                facts.Add(NameFields.Date, d1, "P8");
                title = StripPrefix(title, p8a.Value);
            }
            else if (DateTitle().Match(name) is { Success: true } p8 && TryDate(p8.Groups["d"].Value, "yyyyMMdd", out var d2))
            {
                facts.Add(NameFields.Date, d2, "P8");
                title = StripPrefix(title, p8.Value);
            }
        }

        if (On("P7") && MonthTitle().Match(name) is { Success: true } p7 && TryDate(p7.Groups["d"].Value, "yyyyMM", out var month))
        {
            facts.Add(NameFields.Date, month, "P7");
            title = StripPrefix(title, p7.Value);
        }

        if (On("P14"))
        {
            foreach (Match m in DlsiteId().Matches(name))
            {
                facts.Add(NameFields.ExternalId, "dlsite:" + m.Groups["id"].Value.ToUpperInvariant(), "P14");
                title = StripId(title, m.Groups["id"].Value);
            }
        }

        if (On("P13"))
        {
            foreach (Match m in NicoId().Matches(name))
            {
                facts.Add(NameFields.ExternalId, "niconico:" + m.Groups["id"].Value.ToLowerInvariant(), "P13");
                title = StripId(title, m.Groups["id"].Value);
            }
        }

        if (On("P12"))
        {
            foreach (Match m in ProductCode().Matches(name))
            {
                // 品番はタイトルに残す（v1.14.1。2026-11-11 ユーザー指摘「タイトルからコードを消してる？やめてほしい」）。ID としても記録する
                facts.Add(NameFields.ExternalId, "product:" + m.Groups["code"].Value, "P12");
            }
        }

        if (On("P11"))
        {
            foreach (Match m in BracketId().Matches(name))
            {
                var id = m.Groups["id"].Value;
                if (DlsiteId().IsMatch(id) || Resolution().IsMatch(id))
                    continue;
                var source = m.Groups["src"].Success ? m.Groups["src"].Value.Trim().ToLowerInvariant() : "id";
                facts.Add(NameFields.ExternalId, source + ":" + id, "P11");
                title = StripId(title, m.Value);
            }
        }

        if (On("P15"))
        {
            if (VersionNumber().Match(name) is { Success: true } version)
                facts.Add(NameFields.Version, version.Groups["v"].Value, "P15");
            if (TrialMark().IsMatch(name))
                facts.Add(NameFields.Edition, "trial", "P15");
            else if (name.Contains("製品版", StringComparison.Ordinal))
                facts.Add(NameFields.Edition, "full", "P15");
        }

        if (On("P16"))
            ParseEpisode(name, facts);

        if (On("P10"))
        {
            var resolutions = Resolution().Matches(name);
            if (resolutions.Count > 0)
            {
                foreach (Match m in resolutions)
                    facts.Add(NameFields.Resolution, m.Groups["res"].Value.ToLowerInvariant(), "P10");
                title = ResolutionWithSeparator().Replace(title, "");
            }
        }

        // 全部を除くと空になる名前（「RJ01234567」だけ等）は元の名前のまま
        title = CollapseSpaces(title);
        return title.Length > 0 ? title : name;
    }

    private static void ParseEpisode(string name, FactCollector facts)
    {
        if (VolumeRange().Match(name) is { Success: true } range)
        {
            facts.Add(NameFields.Volume, Number(range.Groups["a"].Value) + "-" + Number(range.Groups["b"].Value), "P16");
        }
        else if (VolumeNumber().Match(name) is { Success: true } volume)
        {
            facts.Add(NameFields.Volume, Number(volume.Groups["n"].Value), "P16");
        }
        else if (VolumeWord().Match(name) is { Success: true } volumeWord)
        {
            facts.Add(NameFields.Volume, volumeWord.Value, "P16");
        }

        if (EpisodeNumber().Match(name) is { Success: true } episode)
            facts.Add(NameFields.Episode, Number(episode.Groups["n"].Value), "P16");
        else if (EpisodeWord().Match(name) is { Success: true } episodeWord)
            facts.Add(NameFields.Episode, episodeWord.Value, "P16");
        else if (DashEpisode().Match(name) is { Success: true } dash)
            facts.Add(NameFields.Episode, Number(dash.Groups["n"].Value), "P16");
    }

    /// <summary>ユーザー定義パターンを当てる。戻り値は title グループの値（なければ null）。</summary>
    private static string? ApplyUserPattern(UserPattern pattern, Regex regex, string name, FactCollector facts)
    {
        Match match;
        try
        {
            match = regex.Match(name);
        }
        catch (RegexMatchTimeoutException)
        {
            return null;
        }
        if (!match.Success)
            return null;

        string? title = null;
        var id = "U:" + pattern.Name;
        foreach (Group group in match.Groups)
        {
            if (!group.Success || group.Value.Length == 0 || int.TryParse(group.Name, out _))
                continue;
            var value = group.Value.Trim();
            switch (group.Name.ToLowerInvariant())
            {
                case "title":
                    title = value;
                    break;
                case "author":
                    facts.Add(NameFields.Author, value, id);
                    break;
                case "circle":
                    facts.Add(NameFields.Circle, value, id);
                    break;
                case "date":
                    if (TryDate(value, "yyyyMMdd", out var day) || TryDate(value, "yyyy-MM-dd", out day) || TryDate(value, "yyyyMM", out day))
                        facts.Add(NameFields.Date, day, id);
                    break;
                case "id":
                    facts.Add(NameFields.ExternalId, "user:" + value, id);
                    break;
                case "episode":
                    facts.Add(NameFields.Episode, Number(value), id);
                    break;
                case "volume":
                    facts.Add(NameFields.Volume, Number(value), id);
                    break;
                case "version":
                    facts.Add(NameFields.Version, value, id);
                    break;
                case "tag":
                    var colon = value.IndexOf(':');
                    facts.AddTag(colon > 0 ? value[..colon] : "タグ", colon > 0 ? value[(colon + 1)..] : value, id);
                    break;
            }
        }
        return title;
    }

    /// <summary>日付を検証して "yyyy-MM-dd"（月までなら "yyyy-MM"）にする。</summary>
    private static bool TryDate(string text, string format, out string value)
    {
        value = "";
        if (text.Length == 0 || !DateTime.TryParseExact(text, format, CultureInfo.InvariantCulture, DateTimeStyles.None, out var date)
            || date.Year < 1950 || date.Year > 2100)
            return false;
        value = format == "yyyyMM" ? date.ToString("yyyy-MM", CultureInfo.InvariantCulture) : date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        return true;
    }

    private static string Number(string digits) =>
        int.TryParse(digits, NumberStyles.None, CultureInfo.InvariantCulture, out var n) ? n.ToString(CultureInfo.InvariantCulture) : digits;

    private static string CollapseSpaces(string text) => MultiSpace().Replace(text, " ").Trim(' ', '_', '-', '　');

    /// <summary>先頭の「作者; 」「20230819-」などを除く（ほかのパターンで先頭が変わっていれば何もしない）。</summary>
    private static string StripPrefix(string title, string prefix) =>
        title.StartsWith(prefix, StringComparison.Ordinal) ? title[prefix.Length..].TrimStart(' ', '_', '-', '　') : title;

    /// <summary>ID を、囲みの括弧と前後の区切りごと除く（「[RJ01234567] 題」「題 (sm123)」「RJ01234567_題」）。</summary>
    private static string StripId(string title, string id) =>
        Regex.Replace(title, @"[\s_]*[\[(（【]?" + Regex.Escape(id) + @"[\])）】]?[\s_]*", " ");

    /// <summary>重複を除いて値を集める。タグは P20 が有効なら表記揺れを同じものとみなす。</summary>
    private sealed class FactCollector(bool normalizeTags)
    {
        private readonly HashSet<(string, string)> _seen = [];

        public List<NameFact> Facts { get; } = [];

        public void Add(string field, string value, string pattern)
        {
            value = value.Trim();
            if (value.Length == 0)
                return;
            var key = field == NameFields.Tag && normalizeTags ? TagKey(value) : value;
            if (_seen.Add((field, key)))
                Facts.Add(new NameFact(field, value, pattern));
        }

        public void AddTag(string axis, string value, string pattern) => Add(NameFields.Tag, axis.Trim() + ":" + value.Trim(), pattern);
    }

    // ---- 祖先フォルダー ----

    [GeneratedRegex(@"^(?<n>\d{1,3})_(?<name>.+)$")]
    private static partial Regex OrderedFolder();

    [GeneratedRegex(@"^@{1,2}(?<axis>[^\^@]+)\^(?<value>.+)$")]
    private static partial Regex AxisFolder();

    [GeneratedRegex(@"^@{1,2}(?<name>[^\^@]+)$")]
    private static partial Regex SpecialFolder();

    [GeneratedRegex(@"^(?:\d{1,3} |[A-Z]{1,3}-)(?<cat>\D.*)$")]
    private static partial Regex CategoryFolder();

    [GeneratedRegex(@"^(?<author>[^()（）]+?)\s*[(（](?<circle>[^()（）]+)[)）]$")]
    private static partial Regex AuthorCircleFolder();

    // ---- 作品の名前 ----

    [GeneratedRegex(@"^(?<d>(?:19|20)\d{6})_(?<t>\d{6})(?:_\d+)?$")]
    private static partial Regex CameraName();

    [GeneratedRegex(@"^(?<base>.+?) \(\d{1,3}\)$")]
    private static partial Regex DuplicateNumber();

    [GeneratedRegex(@"^(?<base>.+\.(?:mp4|webm|mov|jpe?g|png|gif))-Twitter$", RegexOptions.IgnoreCase)]
    private static partial Regex DuplicateTwitter();

    [GeneratedRegex(@"^(?<author>.+?)__\[(?<id>[^\]]+)\]__(?<title>.+?)(?:\((?<date>\d{6})\))?$")]
    private static partial Regex CircleIdTitle();

    [GeneratedRegex(@"^(?<src>[^\^\s][^\^]{0,39}?)\s*\^\s*\S")]
    private static partial Regex SourcePrefix();

    [GeneratedRegex(@"^(?<author>[^;；]{1,60}?)\s*[;；]\s*\S")]
    private static partial Regex AuthorSemicolon();

    [GeneratedRegex(@"^(?<author>[^\-]{1,60}?) - (?<d>(?:19|20)\d{6}) - ")]
    private static partial Regex AuthorDateTitle();

    [GeneratedRegex(@"^(?<d>(?:19|20)\d{6})(?!\d)\s*-")]
    private static partial Regex DateTitle();

    [GeneratedRegex(@"^(?<d>(?:19|20)\d{4})(?!\d)\s")]
    private static partial Regex MonthTitle();

    [GeneratedRegex(@"(?<![A-Za-z0-9])(?<id>(?:RJ|VJ|BJ)\d{6,8})(?!\d)", RegexOptions.IgnoreCase)]
    private static partial Regex DlsiteId();

    [GeneratedRegex(@"(?<![A-Za-z0-9])(?<id>(?:sm|nm|so)\d{4,10})(?!\d)", RegexOptions.IgnoreCase)]
    private static partial Regex NicoId();

    // 大文字だけ（「part-1」等を拾わない）。先頭の 4K は画質の印
    [GeneratedRegex(@"(?<![A-Za-z0-9])(?:4K)?(?<code>[A-Z]{2,6}-\d{2,5})(?![A-Za-z0-9])")]
    private static partial Regex ProductCode();

    /// <summary>名前に品番（P12）があるか（v1.14.1 で品番をタイトルに残すようにしたので、前に取り込んだ作品のタイトルを読み直す）。</summary>
    public static bool HasProductCode(string name) => ProductCode().IsMatch(name);

    /// <summary>名前の中の品番（なければ null。2 つ以上あれば、先のもの）。</summary>
    public static string? ProductCodeIn(string name) => ProductCode().Match(name) is { Success: true } m ? m.Groups["code"].Value : null;

    // 数字を含む 4〜20 字の [ID]、続く [Source] は任意
    [GeneratedRegex(@"\[(?<id>(?=[A-Za-z0-9_\-]*\d)[A-Za-z0-9_\-]{4,20})\](?:\s*\[(?<src>[A-Za-z][A-Za-z0-9 .]{1,20})\])?")]
    private static partial Regex BracketId();

    // ver1.4.1 / ver.2 / v1.0（「V0001」のような ID は版数にしない）
    [GeneratedRegex(@"(?<![A-Za-z0-9])(?:ver\.?\s?(?<v>\d+(?:\.\d+){0,3})|v(?<v>\d+(?:\.\d+){1,3}))(?![\d.])", RegexOptions.IgnoreCase)]
    private static partial Regex VersionNumber();

    [GeneratedRegex(@"体験版|(?<![A-Za-z])(?:trial|demo)(?![A-Za-z])", RegexOptions.IgnoreCase)]
    private static partial Regex TrialMark();

    [GeneratedRegex(@"(?<a>\d{1,3})\s*[~〜～\-]\s*(?<b>\d{1,3})\s*巻")]
    private static partial Regex VolumeRange();

    [GeneratedRegex(@"(?:第\s*)?(?<n>\d{1,3})\s*巻|(?<![A-Za-z])vol\.?\s?(?<n>\d{1,3})(?!\d)", RegexOptions.IgnoreCase)]
    private static partial Regex VolumeNumber();

    [GeneratedRegex(@"[上中下]巻")]
    private static partial Regex VolumeWord();

    [GeneratedRegex(@"#(?<n>\d{1,4})(?!\d)|第\s*(?<n>\d{1,4})\s*話|(?<![A-Za-z])(?:ep|episode|part)\.?\s?(?<n>\d{1,4})(?!\d)", RegexOptions.IgnoreCase)]
    private static partial Regex EpisodeNumber();

    [GeneratedRegex(@"[前中後]編")]
    private static partial Regex EpisodeWord();

    // アニメのテンプレート「作品名 - 01」（8 桁の日付は含めない）
    [GeneratedRegex(@" - (?<n>\d{2,3})(?!\d)(?=\s|$)")]
    private static partial Regex DashEpisode();

    [GeneratedRegex(@"(?<![A-Za-z0-9])(?<res>(?:\d{3,4}p|[248]k)(?:\d{2,3}(?:fps)?)?)(?![A-Za-z0-9])", RegexOptions.IgnoreCase)]
    private static partial Regex Resolution();

    [GeneratedRegex(@"[\s_\-]*[\[(]?(?<![A-Za-z0-9])(?:\d{3,4}p|[248]k)(?:\d{2,3}(?:fps)?)?(?![A-Za-z0-9])[\])]?", RegexOptions.IgnoreCase)]
    private static partial Regex ResolutionWithSeparator();

    [GeneratedRegex(@"\s{2,}")]
    private static partial Regex MultiSpace();
}
