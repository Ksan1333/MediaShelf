using System.IO;
using MediaShelf.Core.Catalog;

namespace MediaShelf.Organizing;

/// <summary>
/// 完全バックアップの突き合わせ（2026-11-20 完全バックアップの改善の段階③）。両側の一覧を、同じ（規則 1）・要るもの（足りない・中身が違う）・
/// 置き場（バックアップ先にだけあるもの・中身が違う古い方）に分け、要るものを置き場と次の順に突き合わせる（最初に当たったもので決める）。
/// 規則 3: 中のファイル（相対パス・大きさ・日時）の半分以上が一致する置き場のフォルダーが 1 つだけ → フォルダーごと移し、中は差分だけ。
/// 規則 4: 大きさ・日時・名前が 1 対 1 → 移す（読まない）。規則 5: 大きさ・日時・拡張子だけが 1 対 1 → 先頭・中ほど・末尾を 64KB ずつ読み比べ、同じなら移す。
/// 規則 6: 候補が 2 つ以上 → 相対パスがいちばん近いものを選ぶ（決まらなければ写す）。規則 7: どれにも当たらなければ 1 ファイルずつ写す。
/// 規則 2（段階④）: 前回同じだったファイルのファイル ID が、今は別の場所にある → 置き場の前回の場所のものを移す（読まない）。
/// 規則 2 は、フォルダーごと移すもの（規則 3）を決めたあとに残ったファイルに使う（名前を変えたフォルダーは、中のファイルを 1 つずつ移すより、フォルダーごと移す方が速い）。
/// </summary>
internal sealed class BackupPlanner(Func<string, string> sourcePath, Func<string, string> backupPath, ScannedSide source, ScannedSide backup,
    ICollection<(string Path, long Bytes)>? sameFiles, CancellationToken cancellationToken)
{
    /// <summary>規則 5・6 で比べる候補の上限（これより多ければ、名前が同じものだけを候補にする。それでも多ければ、どれがどれか分からないので写す）。</summary>
    private const int MaxCandidates = 32;

    /// <summary>規則 3 で、同じ名前・大きさの置き場のファイルがこれより多ければ、そのファイルでは選ばない（どのフォルダーのものか手がかりにならず、比べるのに時間がかかる）。</summary>
    private const int MaxFolderVoters = 256;

    /// <summary>置き場の 1 つのファイル。Path はフォルダーごと移したあとの場所（読むときは Original.Path）。Consumed は移す元に決まった・フォルダーごと移して同じになったもの。</summary>
    private sealed class PoolFile(ScannedFile original)
    {
        public ScannedFile Original { get; } = original;

        public string Path { get; set; } = original.Path;

        public long Length => Original.Length;

        public DateTime WrittenUtc => Original.WrittenUtc;

        public string Name => Original.Name;

        public bool Consumed { get; set; }
    }

    private sealed record FileMove(ScannedFile Needed, PoolFile From, int Rule, int Candidates);

    private readonly HashSet<string> _blocked = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// 前回の記録（段階④。記録したときのバックアップ元のボリュームのシリアル番号と、1 件。今とシリアル番号が同じ組の分だけ）。
    /// まとめて比べるとき（段階⑤）は、相対パスに組の番号のフォルダーが付く。
    /// </summary>
    public IReadOnlyList<(uint Serial, MirrorFileRecord Record)> Records { get; init; } = [];

    /// <summary>バックアップ元の相対パスが属する組の、今のボリュームのシリアル番号（ファイル ID を使えなければ null）。</summary>
    public Func<string, uint?> SerialOf { get; init; } = _ => null;

    public BackupSyncPlan Run()
    {
        var unreadable = new List<string>();
        foreach (var path in source.Unreadable)
        {
            unreadable.Add(path.Length == 0 ? "（バックアップ元のフォルダー）" : path);
            _blocked.Add(path);
        }
        foreach (var path in backup.Unreadable)
        {
            unreadable.Add("バックアップ先\\" + path);
            _blocked.Add(path);
        }

        // 大文字小文字だけ違う（Windows では同じ名前）: バックアップ先の名前もそろえる（フォルダーは親から。中身は名前どおりに比べ続ける）
        var caseRenames = new List<BackupSyncRename>();
        foreach (var folder in source.Folders.Values.Order(StringComparer.OrdinalIgnoreCase))
        {
            if (!IsBlocked(folder) && backup.Folders.TryGetValue(folder, out var existing) && !string.Equals(Path.GetFileName(existing), Path.GetFileName(folder), StringComparison.Ordinal))
                caseRenames.Add(new BackupSyncRename(BackupSync.Join(BackupSync.ParentOf(folder), Path.GetFileName(existing)), folder, true, 0, 0, CaseOnly: true));
        }

        // 分ける: 同じ（規則 1）／要るもの（足りない・中身が違う）／置き場（バックアップ先にだけあるもの・中身が違う古い方）
        var needed = new List<ScannedFile>();
        var same = 0;
        foreach (var file in source.Files.Values.OrderBy(f => f.Path, StringComparer.OrdinalIgnoreCase))
        {
            if (IsBlocked(file.Path))
                continue;
            if (backup.Files.TryGetValue(file.Path, out var copy))
            {
                if (!string.Equals(copy.Name, file.Name, StringComparison.Ordinal))
                    caseRenames.Add(new BackupSyncRename(BackupSync.Join(BackupSync.ParentOf(file.Path), copy.Name), file.Path, false, 0, 0, CaseOnly: true));
                if (BackupSync.LooksSame((copy.Length, copy.WrittenUtc), (file.Length, file.WrittenUtc)))
                {
                    same++;
                    sameFiles?.Add((file.Path, file.Length));
                    continue;
                }
            }
            needed.Add(file);
        }
        var pool = new List<PoolFile>();
        foreach (var copy in backup.Files.Values.OrderBy(f => f.Path, StringComparer.OrdinalIgnoreCase))
        {
            if (IsBlocked(copy.Path))
                continue;
            if (source.Files.TryGetValue(copy.Path, out var file) && BackupSync.LooksSame((copy.Length, copy.WrittenUtc), (file.Length, file.WrittenUtc)))
                continue;
            pool.Add(new PoolFile(copy));
        }

        // 規則 3: フォルダーごと移す。移したあとの置き場のファイルの場所を出し、移して同じになったものは要るものから外す
        var poolFolders = backup.Folders.Values.Where(f => !IsBlocked(f) && !source.Folders.ContainsKey(f)).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var missing = source.Folders.Values.Where(f => !IsBlocked(f) && !backup.Folders.ContainsKey(f)).Order(StringComparer.OrdinalIgnoreCase).ToList();
        var claims = ClaimFolders(missing, needed, pool, poolFolders);
        var claimedFrom = claims.ToDictionary(c => c.From, c => c.To, StringComparer.OrdinalIgnoreCase);
        string Moved(string path)
        {
            if (claimedFrom.Count == 0)
                return path;
            for (var up = path; up.Length > 0; up = BackupSync.ParentOf(up))
            {
                if (claimedFrom.TryGetValue(up, out var to))
                    return to + path[up.Length..];
            }
            return path;
        }
        var poolAt = new Dictionary<string, PoolFile>(StringComparer.OrdinalIgnoreCase);
        foreach (var file in pool)
        {
            file.Path = Moved(file.Original.Path);
            poolAt.TryAdd(file.Path, file);
        }
        var backupFolders = backup.Folders.Values.Where(f => !IsBlocked(f)).Select(Moved).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var stillNeeded = new List<ScannedFile>();
        foreach (var file in needed)
        {
            if (poolAt.TryGetValue(file.Path, out var came) && BackupSync.LooksSame((came.Length, came.WrittenUtc), (file.Length, file.WrittenUtc)))
                came.Consumed = true; // フォルダーごと移すと同じ場所に来る（読まない。規則 1 と同じ前提）
            else
                stillNeeded.Add(file);
        }

        // 規則 4〜6: ファイルを置き場から移す
        var moves = MatchFiles(stillNeeded, pool);

        // 残り: 同じ場所に置き場のものがあれば置き換える、なければ写す（規則 7）
        var movedTo = moves.Select(m => m.Needed.Path).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var copies = new List<BackupSyncCopy>();
        var different = new List<string>();
        long differentBytes = 0;
        foreach (var file in stillNeeded)
        {
            if (movedTo.Contains(file.Path))
                continue;
            if ((poolAt.TryGetValue(file.Path, out var there) && !there.Consumed) || backupFolders.Contains(file.Path))
            {
                different.Add(file.Path);
                differentBytes += file.Length;
            }
            else
                copies.Add(new BackupSyncCopy(file.Path, false, 1, file.Length));
        }
        var folders = source.Folders.Values.Where(f => !IsBlocked(f) && !backupFolders.Contains(f)).Order(StringComparer.OrdinalIgnoreCase).ToList();

        // 最後にごみ箱フォルダーへ移すもの: バックアップ元にないいちばん上のフォルダーごと（中に残るものを数える）と、ほかの残ったファイル。
        // 置き換えるものの古い方は置き換えのときに移す。移す先・作るフォルダーの場所にあるもの（Occupants）は、そのとき先にずらす
        var neededPaths = stillNeeded.Select(f => f.Path).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var differentPaths = different.ToHashSet(StringComparer.OrdinalIgnoreCase);
        var poolFoldersNow = backupFolders.Where(f => !source.Folders.ContainsKey(f)).ToHashSet(StringComparer.OrdinalIgnoreCase);
        // 2026-11-20 段階⑤: 除外の型に当たるものを中に持つフォルダーは、フォルダーごとはごみ箱フォルダーへ移さない（中の除外していないものだけを移す）
        var keep = backup.HasExcluded.Select(Moved).ToHashSet(StringComparer.OrdinalIgnoreCase);
        bool Trashable(string folder) => poolFoldersNow.Contains(folder) && !keep.Contains(folder);
        var extraFolders = poolFoldersNow.Where(f => Trashable(f) && !Trashable(BackupSync.ParentOf(f)) && !neededPaths.Contains(f))
            .ToDictionary(f => f, _ => (Files: 0, Bytes: 0L), StringComparer.OrdinalIgnoreCase);
        var extras = new List<BackupSyncExtra>();
        foreach (var file in pool)
        {
            if (file.Consumed || differentPaths.Contains(file.Path))
                continue;
            string? top = null;
            for (var up = BackupSync.ParentOf(file.Path); up.Length > 0 && Trashable(up); up = BackupSync.ParentOf(up))
                top = up;
            if (top is null)
                extras.Add(new BackupSyncExtra(file.Path, false, 1, file.Length));
            else if (extraFolders.TryGetValue(top, out var count))
                extraFolders[top] = (count.Files + 1, count.Bytes + file.Length);
        }
        extras.AddRange(extraFolders.Select(e => new BackupSyncExtra(e.Key, true, e.Value.Files, e.Value.Bytes)));
        extras.Sort((a, b) => StringComparer.OrdinalIgnoreCase.Compare(a.Path, b.Path));
        var occupants = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var file in pool)
        {
            if (neededPaths.Contains(file.Path) || source.Folders.ContainsKey(file.Path))
                occupants.Add(file.Path);
        }
        foreach (var folder in poolFoldersNow)
        {
            if (neededPaths.Contains(folder))
                occupants.Add(folder);
        }

        var renames = new List<BackupSyncRename>(caseRenames);
        renames.AddRange(claims.Select(c => new BackupSyncRename(c.From, c.To, true, c.Files, c.Bytes) { Rule = 3 }));
        renames.AddRange(Schedule(moves).Select(m => new BackupSyncRename(m.From.Path, m.Needed.Path, false, 1, m.From.Length)
        {
            Rule = m.Rule,
            Candidates = m.Candidates,
            WrittenUtc = m.From.WrittenUtc,
        }));
        return new BackupSyncPlan(copies, extras, different, same, unreadable, renames)
        {
            Partials = backup.Partials,
            Folders = folders,
            Occupants = [.. occupants.Order(StringComparer.OrdinalIgnoreCase)],
            DifferentBytes = differentBytes,
            // ファイル ID を読めたもの（読めた組だけ）。どの組のシリアル番号かは呼ぶ側が付ける
            SourceFiles = [.. source.Files.Values.Where(f => f.FileId != 0 && !IsBlocked(f.Path)).Select(f => new MirrorFileRecord(f.Path, f.Length, f.WrittenUtc, f.FileId))],
        };
    }

    /// <summary>
    /// 規則 3: 足りないフォルダー（親から順に）ごとに、中のファイル（相対パス・大きさ・日時）の半分以上が一致し、置き場のフォルダーの中の半分以上も一致する
    /// 置き場のフォルダーが 1 つだけなら、そのフォルダーを移すことにする。候補は、置き場のファイルを名前と大きさで引く索引で絞る（全部の組み合わせは比べない）。
    /// 移すと決めたフォルダーと、その中・その上のフォルダーは、ほかの足りないフォルダーには使わない（中のファイルは規則 4〜6 で使える）。
    /// </summary>
    private List<(string From, string To, int Files, long Bytes)> ClaimFolders(List<string> missing, List<ScannedFile> needed, List<PoolFile> pool,
        HashSet<string> poolFolders)
    {
        var claims = new List<(string From, string To, int Files, long Bytes)>();
        if (missing.Count == 0 || poolFolders.Count == 0)
            return claims;
        var index = new Dictionary<(string Name, long Length), List<PoolFile>>();
        var poolCount = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        foreach (var file in pool)
        {
            Add(index, (file.Name.ToUpperInvariant(), file.Length), file);
            for (var folder = BackupSync.ParentOf(file.Path); poolFolders.Contains(folder); folder = BackupSync.ParentOf(folder))
                poolCount[folder] = poolCount.GetValueOrDefault(folder) + 1;
        }
        var missingSet = missing.ToHashSet(StringComparer.OrdinalIgnoreCase);
        var filesIn = new Dictionary<string, List<ScannedFile>>(StringComparer.OrdinalIgnoreCase);
        var foldersIn = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        foreach (var file in needed)
        {
            if (missingSet.Contains(BackupSync.ParentOf(file.Path)))
                Add(filesIn, BackupSync.ParentOf(file.Path), file);
        }
        foreach (var folder in missing)
        {
            if (missingSet.Contains(BackupSync.ParentOf(folder)))
                Add(foldersIn, BackupSync.ParentOf(folder), folder);
        }
        var backupChildren = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        foreach (var folder in backup.Folders.Values)
            Add(backupChildren, BackupSync.ParentOf(folder), folder);

        var present = backup.Folders.Keys.Where(f => !IsBlocked(f)).ToHashSet(StringComparer.OrdinalIgnoreCase); // フォルダーごと移したあとにあるフォルダー
        var unavailable = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var folder in missing)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (present.Contains(folder))
                continue; // 上のフォルダーといっしょに来る
            var files = Under(folder, filesIn, foldersIn);
            if (files.Count == 0)
                continue; // 空のフォルダーは中身で見分けられない
            var votes = new Dictionary<string, (int Files, long Bytes)>(StringComparer.OrdinalIgnoreCase);
            foreach (var file in files)
            {
                if (!index.TryGetValue((file.Name.ToUpperInvariant(), file.Length), out var candidates) || candidates.Count > MaxFolderVoters)
                    continue;
                var inner = file.Path[(folder.Length + 1)..];
                foreach (var candidate in candidates)
                {
                    var path = candidate.Original.Path;
                    if (path.Length <= inner.Length + 1 || path[path.Length - inner.Length - 1] != '\\' || !path.EndsWith(inner, StringComparison.OrdinalIgnoreCase)
                        || !BackupSync.LooksSame((candidate.Length, candidate.WrittenUtc), (file.Length, file.WrittenUtc)))
                        continue;
                    var from = path[..(path.Length - inner.Length - 1)];
                    if (!poolFolders.Contains(from) || unavailable.Contains(from))
                        continue;
                    var vote = votes.GetValueOrDefault(from);
                    votes[from] = (vote.Files + 1, vote.Bytes + file.Length);
                }
            }
            var qualified = votes.Where(v => v.Value.Files * 2 >= files.Count && v.Value.Files * 2 >= poolCount.GetValueOrDefault(v.Key)).ToList();
            if (qualified.Count != 1)
                continue; // 当たるフォルダーがない・2 つ以上ある（どれを移したか分からない）
            var (claimed, (count, bytes)) = (qualified[0].Key, qualified[0].Value);
            claims.Add((claimed, folder, count, bytes));
            unavailable.Add(claimed);
            for (var up = BackupSync.ParentOf(claimed); up.Length > 0; up = BackupSync.ParentOf(up))
                unavailable.Add(up);
            present.Add(folder);
            var stack = new Stack<string>([claimed]);
            while (stack.TryPop(out var current))
            {
                if (!backupChildren.TryGetValue(current, out var children))
                    continue;
                foreach (var child in children)
                {
                    unavailable.Add(child);
                    present.Add(folder + child[claimed.Length..]);
                    stack.Push(child);
                }
            }
        }
        return claims;
    }

    /// <summary>足りないフォルダーの中の要るファイル（下のフォルダーの中も）。</summary>
    private static List<ScannedFile> Under(string folder, Dictionary<string, List<ScannedFile>> filesIn, Dictionary<string, List<string>> foldersIn)
    {
        var result = new List<ScannedFile>();
        var stack = new Stack<string>([folder]);
        while (stack.TryPop(out var current))
        {
            if (filesIn.TryGetValue(current, out var files))
                result.AddRange(files);
            if (foldersIn.TryGetValue(current, out var children))
            {
                foreach (var child in children)
                    stack.Push(child);
            }
        }
        return result;
    }

    /// <summary>
    /// 規則 2: 前回同じだったファイル（記録）のファイル ID が、今は別の場所にある要るファイルなら、置き場の前回の場所のものを移す（読まない）。
    /// 要るファイルが記録から変わっていない（大きさ・更新日時）、置き場のものも記録のときのまま、のときだけ。同じ ID が 2 つ以上（ハードリンク）なら使わない。
    /// </summary>
    private void MatchById(List<ScannedFile> needed, List<PoolFile> pool, Action<ScannedFile, PoolFile, int, int> take)
    {
        if (Records.Count == 0 || needed.Count == 0)
            return;
        // ファイル ID はボリュームごとなので、シリアル番号と組にして引く（まとめて比べる組のバックアップ元が別のドライブでも取り違えない）
        var records = new Dictionary<(uint, long), MirrorFileRecord>();
        var ambiguous = new HashSet<(uint, long)>();
        foreach (var (serial, record) in Records)
        {
            if (record.FileId != 0 && !records.TryAdd((serial, record.FileId), record))
                ambiguous.Add((serial, record.FileId));
        }
        var seen = new HashSet<(uint, long)>();
        foreach (var file in needed)
        {
            if (file.FileId != 0 && SerialOf(file.Path) is { } serial && !seen.Add((serial, file.FileId)))
                ambiguous.Add((serial, file.FileId));
        }
        var poolAt = new Dictionary<string, PoolFile>(StringComparer.OrdinalIgnoreCase);
        foreach (var file in pool)
            poolAt.TryAdd(file.Original.Path, file);
        foreach (var file in needed)
        {
            if (file.FileId == 0 || SerialOf(file.Path) is not { } serial || ambiguous.Contains((serial, file.FileId))
                || !records.TryGetValue((serial, file.FileId), out var record)
                || string.Equals(record.Path, file.Path, StringComparison.OrdinalIgnoreCase)
                || !poolAt.TryGetValue(record.Path, out var from) || from.Consumed
                || !BackupSync.LooksSame((record.Length, record.WrittenUtc), (file.Length, file.WrittenUtc))
                || !BackupSync.LooksSame((record.Length, record.WrittenUtc), (from.Length, from.WrittenUtc)))
                continue;
            take(file, from, 2, 1);
        }
    }

    /// <summary>
    /// 規則 2・4〜6: 要るファイルを、まず前回のファイル ID で（規則 2）、次に大きさ・更新日時（2 秒まで）・拡張子が同じ置き場のファイルと突き合わせる。
    /// 規則 4（名前も同じで 1 対 1）は読まない。規則 5（1 対 1）と規則 6（候補が 2 つ以上・名前が違う）は先頭・中ほど・末尾を読み比べて同じときだけ。
    /// </summary>
    private List<FileMove> MatchFiles(List<ScannedFile> needed, List<PoolFile> pool)
    {
        var moves = new List<FileMove>();
        var taken = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        void Take(ScannedFile file, PoolFile from, int rule, int count)
        {
            moves.Add(new FileMove(file, from, rule, count));
            from.Consumed = true;
            taken.Add(file.Path);
        }
        MatchById(needed, pool, Take);

        var index = new Dictionary<(long Length, string Extension, long Slot), List<PoolFile>>();
        foreach (var file in pool)
        {
            if (!file.Consumed && file.Length > 0) // 空のファイルは写しても同じなので突き合わせない（同じ日時の空のファイルが多いと候補が増えすぎる）
                Add(index, (file.Length, Extension(file.Name), Slot(file.WrittenUtc)), file);
        }
        if (needed.Count == 0 || index.Count == 0)
            return moves;
        var candidates = new Dictionary<string, (ScannedFile File, List<PoolFile> List)>(StringComparer.OrdinalIgnoreCase);
        foreach (var file in needed)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (file.Length == 0 || taken.Contains(file.Path))
                continue;
            var list = new List<PoolFile>();
            var slot = Slot(file.WrittenUtc);
            var extension = Extension(file.Name);
            for (var offset = -1L; offset <= 1; offset++)
            {
                if (!index.TryGetValue((file.Length, extension, slot + offset), out var found))
                    continue;
                foreach (var candidate in found)
                {
                    if (BackupSync.LooksSame((candidate.Length, candidate.WrittenUtc), (file.Length, file.WrittenUtc)))
                        list.Add(candidate);
                }
            }
            if (list.Count > MaxCandidates)
                list = list.Where(c => SameName(file, c)).Take(MaxCandidates + 1).ToList();
            if (list.Count is > 0 and <= MaxCandidates)
                candidates[file.Path] = (file, list);
        }

        // 規則 4: 大きさ・日時・名前が 1 対 1（読まない。規則 1 と同じ前提）
        var named = new Dictionary<PoolFile, int>();
        foreach (var (file, list) in candidates.Values)
        {
            foreach (var candidate in list.Where(c => SameName(file, c)))
                named[candidate] = named.GetValueOrDefault(candidate) + 1;
        }
        foreach (var (file, list) in candidates.Values)
        {
            if (list.Where(c => SameName(file, c)).ToList() is [var only] && named[only] == 1)
                Take(file, only, 4, 1);
        }

        // 規則 5: 大きさ・日時・拡張子だけが 1 対 1（先頭・中ほど・末尾を読み比べ、同じなら移す）
        var open = new Dictionary<PoolFile, int>();
        foreach (var (file, list) in candidates.Values)
        {
            if (taken.Contains(file.Path))
                continue;
            foreach (var candidate in list.Where(c => !c.Consumed))
                open[candidate] = open.GetValueOrDefault(candidate) + 1;
        }
        var failed = new HashSet<(string, PoolFile)>();
        foreach (var (file, list) in candidates.Values)
        {
            if (taken.Contains(file.Path) || list.Where(c => !c.Consumed).ToList() is not [var only] || open[only] != 1)
                continue;
            cancellationToken.ThrowIfCancellationRequested();
            if (SamplesEqual(file, only))
                Take(file, only, 5, 1);
            else
                failed.Add((file.Path, only));
        }

        // 規則 6: 候補が 2 つ以上: 相対パスがいちばん近いものを選ぶ。同じくらい近いものが 2 つ以上なら、どれか分からないので写す
        var pairs = new List<(ScannedFile File, PoolFile From, int Score)>();
        foreach (var (file, list) in candidates.Values)
        {
            if (taken.Contains(file.Path))
                continue;
            var free = list.Where(c => !c.Consumed && !failed.Contains((file.Path, c))).ToList();
            if (free.Count is 0 or > MaxCandidates)
                continue;
            pairs.AddRange(free.Select(c => (file, c, Closeness(file.Path, c.Path))));
        }
        pairs.Sort((a, b) => a.Score != b.Score ? b.Score.CompareTo(a.Score)
            : StringComparer.OrdinalIgnoreCase.Compare(a.File.Path, b.File.Path) is var byFile and not 0 ? byFile
            : StringComparer.OrdinalIgnoreCase.Compare(a.From.Path, b.From.Path));
        var pairsOf = pairs.GroupBy(p => p.File.Path, StringComparer.OrdinalIgnoreCase).ToDictionary(g => g.Key, g => g.ToList(), StringComparer.OrdinalIgnoreCase);
        var givenUp = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (file, from, score) in pairs)
        {
            if (taken.Contains(file.Path) || givenUp.Contains(file.Path) || from.Consumed)
                continue;
            if (pairsOf[file.Path].Any(p => p.Score == score && !ReferenceEquals(p.From, from) && !p.From.Consumed))
            {
                givenUp.Add(file.Path);
                continue;
            }
            cancellationToken.ThrowIfCancellationRequested();
            if (SameName(file, from) || SamplesEqual(file, from))
                Take(file, from, 6, candidates[file.Path].List.Count);
        }
        return moves;
    }

    /// <summary>
    /// 移す順: 行き先にある置き場のものを先に移す（その移すものを先に行う）。入れ替え（A と B）のように輪になるときは、行うときにどちらかを先にずらす。
    /// </summary>
    private static List<FileMove> Schedule(List<FileMove> moves)
    {
        var vacates = new Dictionary<string, FileMove>(StringComparer.OrdinalIgnoreCase);
        foreach (var move in moves)
            vacates.TryAdd(move.From.Path, move);
        var ordered = new List<FileMove>(moves.Count);
        var done = new HashSet<FileMove>(ReferenceEqualityComparer.Instance);
        var chain = new List<FileMove>();
        var visiting = new HashSet<FileMove>(ReferenceEqualityComparer.Instance);
        foreach (var start in moves)
        {
            chain.Clear();
            visiting.Clear();
            for (var current = start; !done.Contains(current) && visiting.Add(current);)
            {
                chain.Add(current);
                if (!vacates.TryGetValue(current.Needed.Path, out var next))
                    break;
                current = next;
            }
            for (var i = chain.Count - 1; i >= 0; i--)
            {
                if (done.Add(chain[i]))
                    ordered.Add(chain[i]);
            }
        }
        return ordered;
    }

    private bool SamplesEqual(ScannedFile file, PoolFile candidate) =>
        ContentVerifier.SamplesEqual(sourcePath(file.Path), backupPath(candidate.Original.Path), BackupSync.SampleBytes);

    private static bool SameName(ScannedFile file, PoolFile candidate) => string.Equals(file.Name, candidate.Name, StringComparison.OrdinalIgnoreCase);

    /// <summary>2 つの相対パスの近さ: 先頭から同じ文字の数と、末尾から同じ文字の数の和（大文字小文字は区別しない）。</summary>
    internal static int Closeness(string a, string b)
    {
        var limit = Math.Min(a.Length, b.Length);
        var head = 0;
        while (head < limit && char.ToUpperInvariant(a[head]) == char.ToUpperInvariant(b[head]))
            head++;
        var tail = 0;
        while (tail < limit - head && char.ToUpperInvariant(a[^(tail + 1)]) == char.ToUpperInvariant(b[^(tail + 1)]))
            tail++;
        return head + tail;
    }

    private static string Extension(string name) => Path.GetExtension(name).ToUpperInvariant();

    /// <summary>更新日時を 2 秒ごとの枠にする（2 秒まで同じとみなすので、隣の枠まで見る）。</summary>
    private static long Slot(DateTime writtenUtc) => writtenUtc.Ticks / BackupSync.TimeTolerance.Ticks;

    private bool IsBlocked(string path)
    {
        if (_blocked.Count == 0)
            return false;
        if (_blocked.Contains(""))
            return true;
        for (var up = path; up.Length > 0; up = BackupSync.ParentOf(up))
        {
            if (_blocked.Contains(up))
                return true;
        }
        return false;
    }

    private static void Add<TKey, TValue>(Dictionary<TKey, List<TValue>> map, TKey key, TValue value) where TKey : notnull
    {
        if (!map.TryGetValue(key, out var list))
            map[key] = list = [];
        list.Add(value);
    }
}
