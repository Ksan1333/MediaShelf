using System.IO;
using System.Text.RegularExpressions;
using MediaShelf.App.Collect;
using MediaShelf.App.Services;
using MediaShelf.Collecting;
using MediaShelf.Core.Catalog;
using MediaShelf.Core.Model;
using MediaShelf.Reading;

namespace MediaShelf.App.ViewModels;

// ---- 持っているか調べる（2026-12-16 ユーザー希望「そのうえで、オタクな使い方に特化させたい」）----
// 新しいタブの窓（Ctrl+T）に、作品の番号（RJ…）か、集めるで扱うサイトの作品の URL を貼ると、もう持っている作品を出す。
// なければ、そのページをサイトの画面で開ける。調べるのは手元の記録だけで、サイトへは読みに行かない。
public sealed partial class ShellViewModel
{
    /// <summary>サイトのページを開くよう頼まれた（画面が、サイトの画面で開く）。</summary>
    public event Action<string>? SitePageRequested;

    [GeneratedRegex(@"^[RBV]J(\d{6}|\d{8})$", RegexOptions.IgnoreCase)]
    private static partial Regex DlsiteCode();

    /// <summary>作品の番号か URL として読む（どちらでもなければ null）。</summary>
    internal static (string Source, string Id, string Url)? WorkCodeOf(string text)
    {
        if (DlsiteCode().IsMatch(text) && text.ToUpperInvariant() is var code && Sources.IsValidId(Sources.Dlsite, code))
            return (Sources.Dlsite, code, Sources.CanonicalUrl(Sources.Dlsite, code));
        return Sources.TryParseUrl(text, out var source, out var id) ? (source, id, text) : null;
    }

    /// <summary>
    /// 手元の作品のうち、その番号のもの。保存した記録の場所にあるものと、場所に番号が入っているもの（前後に数字が続くものは別の番号）。
    /// 短い番号は、ほかの数字と見分けられないので、記録だけで探す。
    /// </summary>
    internal static IReadOnlyList<WorkSummary> OwnedWorks(IReadOnlyList<WorkSummary> works, IReadOnlyList<RootStatus> roots, string id, IReadOnlyCollection<string> savedPaths)
    {
        var byName = id.Length >= 7 ? new Regex($@"(?<![A-Za-z0-9]){Regex.Escape(id)}(?!\d)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant) : null;
        var saved = roots.Where(r => r.CurrentPath is not null).SelectMany(r => savedPaths
            .Where(p => p.StartsWith(r.CurrentPath!.TrimEnd('\\') + "\\", StringComparison.OrdinalIgnoreCase))
            .Select(p => (RootId: r.Root.Id, Path: p[(r.CurrentPath!.TrimEnd('\\').Length + 1)..].TrimEnd('\\')))).ToList();
        return [.. works.Where(w => byName?.IsMatch(w.SourcePath) == true || saved.Any(s => s.RootId == w.RootId && IsSameOrInside(w.SourcePath, s.Path)))];

        static bool IsSameOrInside(string work, string place) =>
            work.Equals(place, StringComparison.OrdinalIgnoreCase)
            || work.StartsWith(place + "\\", StringComparison.OrdinalIgnoreCase) || place.StartsWith(work + "\\", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>名前（文字と数字だけにしたもの）→ その名前の作品。作品の一覧が入れ替わったら作り直す。</summary>
    private (IReadOnlyList<WorkSummary> Works, bool Video, ILookup<string, WorkSummary> Names)? _namesOfWorks;

    /// <summary>これより短い題名は、たまたま同じになりやすいので比べない。</summary>
    private const int ShortestTitle = 4;

    [GeneratedRegex(@"\s*\(\d{1,3}\)$")]
    private static partial Regex Numbered();

    internal static string TitleKey(string name) => LocalLibrary.Normalize(Numbered().Replace(name, ""));

    /// <summary>
    /// サイトの作品のうち、もう持っているもの（作品の番号 → 手元のもの）。同じ番号を前に保存したか、題名と同じ名前の作品があるもの
    /// （保存するときの名前はサイトの題名なので、記録のないものも名前で分かる）。手元の記録とファイルだけを見て、サイトへは読みに行かない。
    /// </summary>
    internal async Task<IReadOnlyDictionary<string, OwnedCopy>> FindOwnedAsync(Store store, string source, IReadOnlyList<(string Id, string? Title)> items)
    {
        var (works, roots, video) = (_allWorks, _roots, source == Sources.Rule34Video);
        return await Task.Run(() =>
        {
            if (_namesOfWorks is not { } names || !ReferenceEquals(names.Works, works) || names.Video != video)
                _namesOfWorks = names = (works, video, works
                    .Where(w => video ? w.Kind == MediaKind.Video : w.Kind is not (MediaKind.Video or MediaKind.Audio))
                    .ToLookup(w => TitleKey(w.Unit == WorkUnit.File ? Path.GetFileNameWithoutExtension(w.SourcePath) : Path.GetFileName(w.SourcePath)), StringComparer.Ordinal));
            var states = store.GetStates(source, items.Select(i => i.Id));
            var found = new Dictionary<string, OwnedCopy>(StringComparer.Ordinal);
            foreach (var (id, title) in items)
            {
                var saved = states.TryGetValue(id, out var state) && state.Saved;
                var place = saved ? store.GetSavedPath(source, id) : null;
                if (place is { Length: > 0 } && (File.Exists(place) || Directory.Exists(place)))
                {
                    found[id] = Measure(place) with { SameNumber = true };
                    continue;
                }
                // 移したものは、保存したときの名前か、サイトの題名で探す
                var same = new[] { place is null ? null : Path.GetFileNameWithoutExtension(place), title }.OfType<string>().Select(TitleKey).Where(k => k.Length >= ShortestTitle).Distinct()
                    .SelectMany(k => names.Names[k]).DistinctBy(w => w.Id).OrderByDescending(w => w.SizeBytes).ToList();
                if (same.Count > 0)
                {
                    var (pages, length) = _library.LengthOf(same[0], roots);
                    found[id] = new(_library.FullPathOf(same[0], roots) ?? same[0].SourcePath, saved, same[0].SizeBytes, length, pages, same.Count - 1);
                }
                else if (saved)
                    found[id] = new(null, true);
            }
            return (IReadOnlyDictionary<string, OwnedCopy>)found;
        });

        OwnedCopy Measure(string path)
        {
            if (Directory.Exists(path))
                return new(path, true);
            try
            {
                return new(path, true, new FileInfo(path).Length, video ? MediaLength.OfVideo(path) : null, video ? null : MediaLength.PagesOf(path));
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                return new(path, true);
            }
        }
    }

    private async Task LoadOwnedRowsAsync((string Source, string Id, string Url) code, int version)
    {
        var (works, roots, store) = (_allWorks, _roots, Creators?.Store);
        // DLsite と ASMR Online は同じ番号なので、どちらで保存したものも見る
        string[] sources = code.Source is Sources.Dlsite or Sources.AsmrOne ? [Sources.Dlsite, Sources.AsmrOne] : [code.Source];
        var (owned, saved, exists) = await Task.Run(() =>
        {
            var paths = new List<string>();
            try
            {
                if (store is not null)
                    paths.AddRange(sources.Select(s => store.GetSavedPath(s, code.Id)).OfType<string>().Where(p => p.Length > 0));
            }
            catch (Microsoft.Data.Sqlite.SqliteException)
            {
                // 保存の記録を読めない: 名前だけで探す
            }
            var found = OwnedWorks(works, roots, code.Id, paths);
            return (found, paths, found.Count == 0 ? paths.FirstOrDefault(p => File.Exists(p) || Directory.Exists(p)) : null);
        });
        if (version != _paletteVersion)
            return;
        var rows = owned.Take(12).Select(OwnedRow).ToList();
        if (exists is not null)
            rows.Add(new("", Path.GetFileName(exists.TrimEnd('\\')), Path.GetDirectoryName(exists.TrimEnd('\\')) ?? "", "持っています",
                newTab => OpenFolderPath(Directory.Exists(exists) ? exists : Path.GetDirectoryName(exists)!, newTab)));
        var site = Sources.DisplayName(code.Source);
        rows.Add(new("", $"{site} のページを開く", code.Url,
            rows.Count > 0 ? "サイト" : saved.Count > 0 ? "前に保存した（今はない）" : "まだ持っていません", _ => SitePageRequested?.Invoke(code.Url)));
        SetPaletteRows(rows);
    }

    private PaletteRow OwnedRow(WorkSummary work)
    {
        var row = RowFor(work);
        return new("", row.DisplayName, Path.GetDirectoryName(work.SourcePath) ?? "", "持っています", newTab =>
        {
            if (newTab && row.OpensInViewer)
                _ = OpenWorkInNewTabAsync(row);
            else if (OpenItemCommand.CanExecute(row))
                OpenItemCommand.Execute(row);
        });
    }
}
