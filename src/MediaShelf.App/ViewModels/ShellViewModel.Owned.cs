using System.IO;
using System.Text.RegularExpressions;
using MediaShelf.App.Services;
using MediaShelf.Collecting;
using MediaShelf.Core.Catalog;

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
