using System.IO;
using MediaShelf.App.Services;
using MediaShelf.Collecting;

namespace MediaShelf.App.ViewModels;

/// <summary>アーティストの統合で、ライブラリの作者のフォルダー 1 つをどうするか（名前の変更か、先のフォルダーへ中身をまとめるか）。</summary>
/// <param name="From">統合する側の作者のフォルダー（ルートからの相対パス）。</param>
/// <param name="Into">移す先（ルートからの相対パス）。</param>
/// <param name="IntoExists">移す先のフォルダーがもうある（中身をまとめる）。ない（名前を変える）。</param>
public sealed record AuthorFolderMerge(string RootId, string From, string Into, bool IntoExists, string? RootPath)
{
    public string? FromFull => RootPath is null ? null : Path.Combine(RootPath, From);

    public string? IntoFull => RootPath is null ? null : Path.Combine(RootPath, Into);

    /// <summary>確認画面に出す 1 行。</summary>
    public string Text => IntoExists
        ? $"{From}  →  {Path.GetFileName(Into)} へ中身をまとめる"
        : $"{From}  →  {Path.GetFileName(Into)} に名前を変える";
}

// アーティストの統合（2026-11-13 ユーザー希望「アーティストを統合できるようにしたい。（アーティストの紐づけも統合。）」）のうち、
// ライブラリの「作者^名前」のフォルダーをまとめる部分。集めるの登録（アカウントなど）は ArtistsPage が Store でまとめる。
public sealed partial class ShellViewModel
{
    /// <summary>
    /// fromKey の作者のフォルダーを、intoName の作者のフォルダーへまとめる計画。同じ場所（同じメディアのフォルダーの中）に
    /// 先の作者のフォルダーがあれば中身をまとめ、なければ名前を変える（名前は先の作者の今のフォルダーの名前、なければ「作者^名前」）。
    /// </summary>
    public IReadOnlyList<AuthorFolderMerge> PlanAuthorFolderMerge(string? fromKey, string? intoKey, string intoName)
    {
        if (fromKey is null)
            return [];
        var intoFolders = intoKey is null ? [] : AuthorFolderList(intoKey).ToList();
        var intoFolderName = intoFolders.Count > 0 ? Path.GetFileName(intoFolders[0].Path) : CreatorFolders.Prefix + CreatorFolders.Name(intoName);
        var plan = new List<AuthorFolderMerge>();
        foreach (var (rootId, path) in AuthorFolderList(fromKey).Distinct().OrderBy(f => f.Path, StringComparer.OrdinalIgnoreCase))
        {
            var parent = Path.GetDirectoryName(path) ?? "";
            var existing = intoFolders.FirstOrDefault(f => f.RootId == rootId
                && string.Equals(Path.GetDirectoryName(f.Path) ?? "", parent, StringComparison.OrdinalIgnoreCase));
            var into = existing.Path ?? Path.Combine(parent, intoFolderName);
            var rootPath = _roots.FirstOrDefault(r => r.Root.Id == rootId) is { State: RootState.Online, CurrentPath: { } p } ? p : null;
            plan.Add(new AuthorFolderMerge(rootId, path, into, existing.Path is not null || (rootPath is not null && Directory.Exists(Path.Combine(rootPath, into))), rootPath));
        }
        return plan;
    }

    /// <summary>計画どおりにフォルダーをまとめ、一覧を読み直す。うまくいかなかったことを返す（空なら全部できた）。</summary>
    public async Task<IReadOnlyList<string>> MergeAuthorFoldersAsync(IReadOnlyList<AuthorFolderMerge> plan)
    {
        var roots = _roots;
        var problems = await Task.Run(() =>
        {
            var list = new List<string>();
            foreach (var step in plan)
            {
                if (step.RootPath is null)
                {
                    list.Add($"{step.From}：ドライブが接続されていません");
                    continue;
                }
                if (step.IntoExists)
                {
                    var (error, _, skipped) = _library.MergeFolderInto(step.RootId, step.From, step.Into, roots);
                    if (error is not null)
                        list.Add($"{step.From}：{error}");
                    if (skipped.Count > 0)
                        list.Add($"{step.From}：先に同じ名前があるので残しました（{string.Join("、", skipped.Take(5))}{(skipped.Count > 5 ? $" ほか {skipped.Count - 5} 件" : "")}）");
                }
                else if (_library.RenameFolder(step.RootId, step.From, Path.GetFileName(step.Into), roots) is { } error)
                {
                    list.Add($"{step.From}：{error}");
                }
            }
            return list;
        });
        // 2026-11-17: まとめたフォルダー（元と先）の作品とフォルダーの設定だけを読み直す（前はライブラリ全体を読み直していた）
        await MergeAsync(new WorksChange
        {
            Folders = [.. plan.GroupBy(s => s.RootId, StringComparer.Ordinal)
                .Select(g => (g.Key, (IReadOnlyCollection<string>)[.. g.SelectMany(s => new[] { s.From, s.Into })]))],
            Policies = true,
        });
        return problems;
    }
}
