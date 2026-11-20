using System.IO;
using System.Text.RegularExpressions;
using MediaShelf.Core.Catalog;

namespace MediaShelf.App.Services;

/// <summary>
/// 重複のファイルの場所の種類（2026-11-20 重複画面の段階②。自動で選ぶ規則「ライブラリの中」で、整理対象 → 新着の整理 → ライブラリの外の順に残す。
/// この順番は 2026-11-20 に利用者が決めた）。保管フォルダーのファイルは IsKept で別に扱う（規則 1 で先に残す）。
/// </summary>
public enum DuplicatePlace
{
    /// <summary>ライブラリの整理対象のフォルダー（保管も含む）。</summary>
    Organize,

    /// <summary>ライブラリの新着の整理（受信箱。どの深さの @tmp も）。</summary>
    Inbox,

    /// <summary>ライブラリの外（ダウンロードなど）。</summary>
    Outside,
}

/// <summary>自動で選ぶ規則のうち外せるもの（保管はいつも有効）。有効・無効は設定に覚える（2026-11-20 重複画面の段階②。残す側は段階③）。</summary>
public sealed record DuplicateRuleSet(bool KeepSide = true, bool Library = true, bool CopyName = true, bool Date = true)
{
    public static DuplicateRuleSet All { get; } = new();
}

/// <summary>
/// 1 つの組を規則で絞った結果（2026-11-20 重複画面の段階②）。Keep は残す候補で、それ以外を選ぶ。IsDecided は残すものが 1 件に決まったか
/// （残った候補が全部保管のファイルなら、この画面では選べないので決まった組）。Reason は、決まったなら最後に候補を絞った規則
/// （「ライブラリ（整理対象）」「名前」「日時（作成）」など）、決まっていなければその訳（「同じ日時」など）。
/// </summary>
public sealed record DuplicateChoice(IReadOnlyList<DuplicateFile> Keep, bool IsDecided, string Reason);

/// <summary>
/// 重複の組で、どれを残すかを規則で決める（2026-11-20 ユーザー希望「重複画面が操作しづらい」「日時が一番古いのを残すボタンを付けるとか、フォルダごとに決定するとか」。
/// 重複画面の操作改善の仕様書の段階②）。自動で行うのは選ぶところまでで、ごみ箱へ移すのは今どおり確認画面のあと。
/// 規則は上から順に当てる: 1 保管（いつも）→ 2 残す側のフォルダーの中（段階③）→ 3 ライブラリの中（整理対象 → 新着の整理 → 外）→ 4 名前にコピーの印がないもの
/// → 5 日時が一番古いもの。規則に合う候補が 1 件以上あり、候補の全部ではないときだけ候補を絞り、1 件になったら止める。
/// </summary>
public static partial class DuplicateRules
{
    /// <summary>日時の比べ方: 一番古いものとの差がこの範囲なら同じとみなす（FAT32 の USB メモリや SD カードは 2 秒単位で記録するため）。</summary>
    public static readonly TimeSpan SameTime = TimeSpan.FromSeconds(2);

    public const string KeptReason = "保管";
    public const string KeepSideReason = "残す側";
    public const string NameReason = "名前";
    public const string ModifiedReason = "日時（更新）";
    public const string CreatedReason = "日時（作成）";
    public const string SameTimeReason = "同じ日時";
    public const string NoRuleReason = "規則で決まらない";
    public const string PartOfWorkReason = "作品の一部";
    public const string ManualInfoReason = "手で付けた情報";

    public static string LibraryReason(DuplicatePlace place) => place == DuplicatePlace.Inbox ? "ライブラリ（新着の整理）" : "ライブラリ（整理対象）";

    /// <summary>
    /// 規則を上から当て、残す候補を決める。files は組の全部のファイル。候補が 1 件になるか、残った候補が全部保管のファイルになったら
    /// そこで止める（保管のファイルはこの画面では選べないので、それ以上絞っても選ぶものは変わらない。理由は「保管」のまま）。
    /// </summary>
    public static DuplicateChoice Decide(IReadOnlyList<DuplicateFile> files, DuplicateRuleSet rules, Func<DuplicateFile, bool>? isKeepSide = null)
    {
        IReadOnlyList<DuplicateFile> candidates = files;
        string? reason = null;
        bool Done() => candidates.Count < 2 || candidates.All(f => f.IsKept);
        void Narrow(Func<IReadOnlyList<DuplicateFile>> matchingOf, string why)
        {
            if (Done())
                return;
            var matching = matchingOf();
            if (matching.Count == 0 || matching.Count == candidates.Count)
                return; // 合うものが 0 件か全部なら、その規則は飛ばす
            candidates = matching;
            reason = why;
        }

        // 1. 保管フォルダーのファイル（外せない）
        Narrow(() => [.. candidates.Where(f => f.IsKept)], KeptReason);
        // 2. 残す側のフォルダーの中のファイル（探すフォルダーのチップで決める。2026-11-20 段階③）
        if (rules.KeepSide && isKeepSide is not null)
            Narrow(() => [.. candidates.Where(isKeepSide)], KeepSideReason);
        // 3. ライブラリの中: 整理対象 → 新着の整理 → ライブラリの外（この順番は 2026-11-20 に利用者が決めた）
        if (rules.Library && !Done())
        {
            var best = candidates.Min(f => f.Place);
            Narrow(() => [.. candidates.Where(f => f.Place == best)], LibraryReason(best));
        }
        // 4. 名前にコピーの印がないもの（印を外した名前と比べるのは、候補だけでなく組の全部のファイルの名前）
        if (rules.CopyName && !Done())
        {
            var stems = StemsOf(files);
            Narrow(() => [.. candidates.Where(f => !HasCopyMark(f, stems))], NameReason);
        }
        // 5. 日時が一番古いもの: まず更新日時、同じなら作成日時（エクスプローラーでコピーすると、更新日時はそのままで作成日時がコピーした時刻になる）
        if (rules.Date)
        {
            Narrow(() => Oldest(candidates, f => f.ModifiedUtc), ModifiedReason);
            Narrow(() => Oldest(candidates, f => f.CreatedUtc), CreatedReason);
        }
        if (Done())
            return new DuplicateChoice(candidates, true, reason ?? KeptReason);
        return new DuplicateChoice(candidates, false, rules.Date ? SameTimeReason : NoRuleReason);
    }

    private static IReadOnlyList<DuplicateFile> Oldest(IReadOnlyList<DuplicateFile> files, Func<DuplicateFile, DateTime> time)
    {
        var oldest = files.Min(time);
        return [.. files.Where(f => time(f) - oldest <= SameTime)];
    }

    /// <summary>拡張子を除いた名前の末尾の、ブラウザの保存の「 (1)」「(1)」と、エクスプローラーのコピーの「 - コピー」「 - Copy」（そのあとの「 (2)」も）。</summary>
    [GeneratedRegex(@"^(?<base>.+?)(?: ?\(\d+\)| - (?:コピー|Copy)(?: \(\d+\))?)$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex CopyMarkPattern();

    /// <summary>
    /// 名前にコピーの印があるか。印を外した名前が、組のほかのファイルの名前（拡張子を除く。大文字・小文字は問わない）と同じときだけ印つきにする
    /// （「Track (1).mp3」と「Track (2).mp3」のように、もともとこういう名前のファイルを印つきと誤らないため）。印は重なることがある
    /// （「a (1) - コピー」）ので、外せるだけ外しながら比べる。「IMG_0001_1」のような「_数字」は、カメラの通し番号と見分けられないので印にしない。
    /// </summary>
    public static bool HasCopyMark(DuplicateFile file, IReadOnlyList<DuplicateFile> group) => HasCopyMark(file, StemsOf(group));

    /// <summary>組の全部のファイルの名前（拡張子を除く）。印を外した名前は元の名前より短いので、自分の名前と同じになることはなく、自分を除かなくてよい。</summary>
    private static HashSet<string> StemsOf(IEnumerable<DuplicateFile> group) =>
        group.Select(f => Path.GetFileNameWithoutExtension(f.FullPath)).ToHashSet(StringComparer.OrdinalIgnoreCase);

    private static bool HasCopyMark(DuplicateFile file, HashSet<string> stems)
    {
        var name = Path.GetFileNameWithoutExtension(file.FullPath);
        while (CopyMarkPattern().Match(name) is { Success: true } match)
        {
            name = match.Groups["base"].Value;
            if (stems.Contains(name))
                return true;
        }
        return false;
    }

    /// <summary>
    /// まとめて選ぶ操作の安全の確かめ（2026-11-20 重複画面の段階②。仕様書の「安全のための決まり」の 4・5。1〜3 は選ぶ側で守る）。
    /// picks は今回選ぶファイルと、その組の全部のファイル。otherSelected はほかの組ですでに選んでいるファイル（今回は外さないが、
    /// 作品が作品ごと消えるかの数には入れる）。選ばないファイルとその理由を返す。
    /// 4. 消すと作品ごと消えるファイルで、その作品に手で付けた情報があるもの（理由「手で付けた情報」。ごみ箱から戻しても作品の情報は戻らない）
    /// 5. 作品の一部だけが外れる（作品は残るがファイルが欠ける）ファイル（理由「作品の一部」）。ただし、組で残すファイルが同じ作品の中にあるときは選んでよい
    ///    （中身は作品の中に残る）。その作品のファイルが全部同じ回に選ばれるときは作品ごと消えるので 4 に従う。
    /// 外すと作品ごと消えなくなって、ほかの選んだファイルが「作品の一部」になることがあるので、変わらなくなるまで繰り返す。
    /// </summary>
    public static IReadOnlyDictionary<string, string> Unsafe(IReadOnlyList<(DuplicateFile File, IReadOnlyList<DuplicateFile> Group)> picks,
        IEnumerable<string> otherSelected, DuplicateWorkLinks links)
    {
        var rejected = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var selected = new HashSet<string>(otherSelected, StringComparer.OrdinalIgnoreCase);
        selected.UnionWith(picks.Select(p => p.File.FullPath));
        IReadOnlyList<LinkedWork> WorksOf(string path) => links.WorksOf.TryGetValue(path, out var works) ? works : [];
        while (true)
        {
            var removing = new Dictionary<string, int>(StringComparer.Ordinal);
            foreach (var path in selected)
            {
                foreach (var work in WorksOf(path))
                    removing[work.Id] = removing.GetValueOrDefault(work.Id) + 1;
            }
            var changed = false;
            foreach (var (file, group) in picks)
            {
                if (rejected.ContainsKey(file.FullPath))
                    continue;
                foreach (var work in WorksOf(file.FullPath))
                {
                    var reason = removing.GetValueOrDefault(work.Id) >= work.FileCount
                        ? (work.Manual != ManualWorkInfo.None ? ManualInfoReason : null)
                        : group.Any(k => !selected.Contains(k.FullPath) && WorksOf(k.FullPath).Any(w => w.Id == work.Id)) ? null : PartOfWorkReason;
                    if (reason is null)
                        continue;
                    rejected[file.FullPath] = reason;
                    selected.Remove(file.FullPath);
                    changed = true;
                    break;
                }
            }
            if (!changed)
                return rejected;
        }
    }
}
