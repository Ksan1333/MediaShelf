namespace MediaShelf.Collecting;

/// <summary>前の形で保存した DLsite の作品 1 つを、新しい形へ移す計画（移す元・移す先の作品のフォルダと、その場所を覚えている保存の記録）。</summary>
/// <param name="Assets">この場所を保存済みとして覚えている DLsite の作品（作品番号と、覚えている場所の書き方のまま）。ふつうは 1 つ。</param>
public sealed record DlsiteMove(IReadOnlyList<(string Id, string Path)> Assets, string From, string To);

/// <summary>
/// 前の形（保存先\作者^名前\作品名）で保存した DLsite の作品を、新しい形（保存先\Dlsite\[名前] 作品名）へ移す
/// （2026-11-29 ユーザーの回答「今までの分は新しい形に移す」。移す前に、何をどこへ移すかの一覧を見せて確かめる。ADR 0011）。
/// 同じ保存先の中で名前を変えるだけ（ドライブをまたがない）。名前は前のフォルダの「作者^名前」の名前（登録していないサークルならサークル名）。
/// ASMR Online で保存した作品（今のまま）・見つからない作品・保存先の外に自分で置いた作品・すでに新しい形の作品は動かさない。
/// </summary>
public static class DlsiteMoves
{
    /// <summary>移す計画。移す先に同じ名前があれば「… (2)」にする。</summary>
    public static List<DlsiteMove> Plan(Store store)
    {
        var roots = new[]
            {
                CreatorFolders.DlsiteRoot(store, Dlsite.Voice), CreatorFolders.DlsiteRoot(store, Dlsite.Manga),
                CreatorFolders.DlsiteRoot(store, Dlsite.Video), FileNames.ResolveFolder(store, Sources.Dlsite),
                store.GetSetting(SettingKeys.SaveFolder),
            }
            .OfType<string>().Select(TryFull).OfType<string>().ToHashSet(StringComparer.OrdinalIgnoreCase);
        var moves = new List<DlsiteMove>();
        var taken = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var groups = store.GetDlsiteSavedFolders()
            .Select(a => (a.Id, a.Path, Full: TryFull(a.Path)))
            .Where(a => a.Full is not null)
            .GroupBy(a => a.Full!, StringComparer.OrdinalIgnoreCase)
            .OrderBy(g => g.Key, StringComparer.OrdinalIgnoreCase);
        foreach (var group in groups)
        {
            try
            {
                var from = group.Key;
                if (Path.GetDirectoryName(from) is not { } author || Path.GetDirectoryName(author) is not { } root
                    || AuthorName(Path.GetFileName(author)) is not { } name || !roots.Contains(TryFull(root) ?? root) || !Directory.Exists(from))
                    continue;
                var container = CreatorFolders.DlsiteContainer(root);
                var baseName = CreatorFolders.CircleWorkName(name, Path.GetFileName(from));
                var to = Path.Combine(container, baseName);
                for (var i = 2; taken.Contains(to) || Directory.Exists(to) || File.Exists(to); i++)
                    to = Path.Combine(container, $"{baseName} ({i})");
                taken.Add(to);
                moves.Add(new([.. group.Select(a => (a.Id, a.Path)).Distinct()], from, to));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
            {
                // 読めないドライブなど: 動かさない
            }
        }
        return moves;
    }

    /// <summary>
    /// 計画どおりに作品のフォルダを移し、保存済み・履歴の場所を書き換える。空になった前の「作者^名前」のフォルダは消す。
    /// 移せた計画と、移せなかった作品の説明を返す（使用中など。そのときは元の場所のまま）。
    /// </summary>
    public static (List<DlsiteMove> Moved, List<string> Errors) Apply(Store store, IEnumerable<DlsiteMove> moves, IProgress<int>? progress = null,
        CancellationToken ct = default)
    {
        var moved = new List<DlsiteMove>();
        var errors = new List<string>();
        var done = 0;
        foreach (var m in moves)
        {
            if (ct.IsCancellationRequested)
                break;
            try
            {
                if (Directory.Exists(m.To) || File.Exists(m.To))
                    throw new IOException("移す先に同じ名前のフォルダがあります");
                Directory.CreateDirectory(Path.GetDirectoryName(m.To)!);
                Directory.Move(m.From, m.To);
                try
                {
                    foreach (var (id, path) in m.Assets)
                        store.MoveAssetPath(Sources.Dlsite, id, path, m.To);
                }
                catch
                {
                    // 記録を書き換えられなければ、フォルダも元に戻す（記録と場所がずれないように）
                    try { Directory.Move(m.To, m.From); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
                    throw;
                }
                moved.Add(m);
                DeleteIfEmpty(Path.GetDirectoryName(m.From));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or Microsoft.Data.Sqlite.SqliteException)
            {
                errors.Add($"{Path.GetFileName(m.From)}：{ex.Message}");
            }
            progress?.Report(++done);
        }
        return (moved, errors);
    }

    /// <summary>フォルダの名前が「作者^名前」（全角の＾も）なら名前。</summary>
    static string? AuthorName(string folder)
    {
        var name = folder.Trim();
        if (name.Length <= 3 || !name.StartsWith("作者", StringComparison.Ordinal) || name[2] is not ('^' or '＾'))
            return null;
        var rest = name[3..].Trim();
        return rest.Length == 0 ? null : rest;
    }

    static void DeleteIfEmpty(string? dir)
    {
        if (dir is null)
            return;
        try
        {
            if (Directory.Exists(dir) && !Directory.EnumerateFileSystemEntries(dir).Any())
                Directory.Delete(dir);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    static string? TryFull(string path)
    {
        try { return Path.GetFullPath(path).TrimEnd('\\', '/'); }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException) { return null; }
    }
}
