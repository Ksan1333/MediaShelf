using System.IO;
using System.Text.RegularExpressions;
using MediaShelf.App.Collect;
using MediaShelf.App.Services;
using MediaShelf.Collecting;
using MediaShelf.Core.Catalog;
using MediaShelf.Core.Model;
using MediaShelf.Scanning.Naming;

namespace MediaShelf.App.ViewModels;

/// <summary>サイトの画面に頼む、品番のページ。</summary>
/// <param name="Name">調べている作品の名前（段に出す）。</param>
/// <param name="Apply">「この情報を入れる」を押した。入れたら true（やめたら false）。</param>
public sealed record VideoInfoRequest(string Code, string Name, string Url, Func<VideoPage, Task<bool>> Apply);

/// <summary>
/// 品番のある動画の情報（docs/design/features/av-info.md）。右クリックの「情報を調べる…」で、品番の検索のページをサイトの画面に開き、持ち主が開いた作品のページから入れる。
/// 裏では何も聞かない。入れた情報は品番ごとに覚え、走査や名前の変更のあとも重ねる。
/// </summary>
public sealed partial class ShellViewModel
{
    /// <summary>作者にする出演者の数（全員はタグ「出演:」に入れる）。</summary>
    private const int VideoAuthors = 3;

    private VideoInfoStore? _videoInfo;

    private VideoInfoStore? VideoInfos => _videoInfo ??= string.IsNullOrEmpty(_dataDirectory) ? null : new(Path.Combine(_dataDirectory, "video-info.json"));

    /// <summary>品番のページを開いてほしい（集めるの画面が受け取る）。</summary>
    public event Action<VideoInfoRequest>? VideoPageRequested;

    private static bool HasVideoCode(WorkSummary work) => work.Kind == MediaKind.Video && work.Unit != WorkUnit.Group && ProductGroups.CodeOf(work) is not null;

    /// <summary>「情報を調べる…」を押せるか。R18 の表示がオフのときは、品番のページを開かない。</summary>
    public bool CanPressSiteInfo => SelectedWork is not { } row || !HasVideoCode(row.Work) || ShowR18;

    private async Task LookUpVideoAsync(WorkSummary work)
    {
        if (!ShowR18 || ProductGroups.CodeOf(work) is not { } code)
            return;
        if (await Task.Run(() => _library.LockedWorks(evenOpened: true)(work)))
        {
            StatusText = "鍵付きのコレクションの作品は、品番をサイトへ送らないので調べられません";
            return;
        }
        VideoPageRequested?.Invoke(new(code, work.Title, VideoPages.SearchUrl(code), page => (Group?.Main ?? this).ApplyVideoPageAsync(code, page)));
    }

    /// <summary>ページの情報を、その品番の動画に入れる。ページの品番が違えば、入れる前に確かめる。</summary>
    internal async Task<bool> ApplyVideoPageAsync(string code, VideoPage page)
    {
        if (VideoInfos is not { } infos)
            return false;
        if (page.IsFor(code) == false && !_dialogs.Confirm("品番が違います", $"このページは「{page.Codes[0]}」で、作品の品番は「{code}」です。それでも入れますか？",
            page.Title is { } title ? [$"ページの題名: {title}"] : [], "このまま入れる"))
            return false;
        var works = _allWorks.Where(w => HasVideoCode(w) && ProductGroups.CodeOf(w) == code).ToList();
        await Task.Run(() => infos.Put(Collecting.VideoInfo.From(code, page, DateTimeOffset.Now)));
        await ApplySiteInfoAsync(works, CancellationToken.None);
        if (_effectiveGroupBy == GroupBy.Product)
            ApplyFilter(); // メーカーの付いた見出しにする
        StatusText = works.Count > 1 ? $"「{code}」の動画 {works.Count:N0} 本に、ページの情報を入れました" : $"「{code}」に、ページの情報を入れました";
        return true;
    }

    /// <summary>あとから増えた動画にも、前に入れた情報を重ねる（題名などは走査で入る。タグはここで付ける）。</summary>
    private async Task ApplyVideoInfoAsync()
    {
        if (VideoInfos is not { IsEmpty: false } infos)
            return;
        var works = _allWorks;
        var known = await Task.Run(() => works.Where(w => HasVideoCode(w) && infos.Get(ProductGroups.CodeOf(w)!) is { } info && info.Tags.Count > 0 && !w.Tags.Any(t => info.Tags.Contains(t, StringComparer.OrdinalIgnoreCase))).ToList());
        if (known.Count > 0)
            await ApplySiteInfoAsync(known, CancellationToken.None);
    }

    /// <summary>その場所の動画に重ねる情報（入れていなければ null）。</summary>
    internal static SiteNaming? VideoNamingOf(VideoInfoStore infos, string path, WorkUnit unit)
    {
        if (infos.IsEmpty)
            return null;
        var name = unit == WorkUnit.File ? Path.GetFileNameWithoutExtension(path) : Path.GetFileName(path);
        if (NameParser.ProductCodeIn(name) is not { } code || infos.Get(code) is not { } info)
            return null;
        // 品番は題名に残す（2026-11-11 ユーザー指摘）。何本かに分かれた動画は、番号も残す
        var title = info.Title is not { } found ? null : (found.Contains(code, StringComparison.OrdinalIgnoreCase) ? found : $"{code} {found}") + (PartMark().Match(name) is { Success: true } part ? $" ({part.Groups[1].Value.ToUpperInvariant()})" : "");
        return new(title, null, info.Date, null, null, info.Tags) { Authors = [.. (info.Performers ?? []).Take(VideoAuthors)] };
    }

    /// <summary>品番のすぐうしろの、何本目かの印（「ABC-123-1」「ABC-123_cd2」「ABC-123 B」）。</summary>
    [GeneratedRegex(@"[A-Z]{2,6}-\d{2,5}[\s_\-]+(?:cd|disc|part|pt)?[\s_\-]*(\d{1,2}|[A-Da-d])$", RegexOptions.CultureInvariant)]
    private static partial Regex PartMark();
}
