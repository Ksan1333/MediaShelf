namespace MediaShelf.Organizing;

/// <summary>
/// 途中で止まったファイル操作（ジャーナルが planned / copied のまま終わったもの）。Summary は何が起きたか、Advice はどうすればよいか。
/// CanCleanUp なら、アプリが作った途中のコピー（*.mediashelf-partial）を消して片付けられる（元のファイルには触れない）。
/// </summary>
public sealed record InterruptedOperation(JournalEntry Last, string Summary, string Advice, bool CanCleanUp, IReadOnlyList<string> Partials)
{
    public string Id => Last.Id;
}

/// <summary>
/// 中断した操作の判定と片付け（§5.11「Undo は保証しない。復旧できるもの／手動対応が必要なものを判定して表示する」）。
/// 片付けたもの・確かめたものは、ジャーナルに resolved を書いて一覧から外す。
/// </summary>
public static class JournalRecovery
{
    private static readonly HashSet<string> OpenStates = ["planned", "copied"];

    public static IReadOnlyList<InterruptedOperation> Find(OperationJournal journal)
    {
        var result = new List<InterruptedOperation>();
        foreach (var group in journal.ReadAll().GroupBy(e => e.Id))
        {
            var last = group.Last();
            if (OpenStates.Contains(last.State))
                result.Add(Classify(last));
        }
        return result;
    }

    /// <summary>
    /// 自動で片付ける操作か（2026-11-23 ユーザー指摘「バックアップで途中で止まった操作が高頻度で出る」）: バックアップへのコピー（"copy"）は元に触れず、
    /// 先には照合が済んだものだけを先の名前にするので、途中で止まっても（バックアップ中にアプリを閉じた・強制終了した）残るのは途中のコピーだけ。
    /// 元がすべて残っていれば、途中のコピーを消すだけで、次のバックアップがもう一度写す。ユーザーに確かめてもらうことはない。
    /// </summary>
    public static bool IsAutoResolvable(InterruptedOperation operation) =>
        operation.Last.Operation == "copy" && operation.Last.Moves.Count > 0
        && operation.Last.Moves.All(m => Path.IsPathRooted(m.From) && Exists(m.From));

    /// <summary>
    /// 途中で止まったバックアップへのコピーを片付けて、記録に resolved を書く（<see cref="IsAutoResolvable"/>）。残りの操作を返す（画面に出すもの）。
    /// 途中のコピーを消せなかったものは残す（次に見るときにまた試す）。
    /// </summary>
    public static IReadOnlyList<InterruptedOperation> FindAndAutoResolve(OperationJournal journal)
    {
        var remaining = new List<InterruptedOperation>();
        foreach (var operation in Find(journal))
        {
            if (!IsAutoResolvable(operation) || !RemoveCopyPartials(operation))
            {
                remaining.Add(operation);
                continue;
            }
            Resolve(operation, journal, "バックアップへのコピーの途中で止まった分を自動で片付けました（次のバックアップでもう一度写します）");
        }
        return remaining;
    }

    /// <summary>コピーの途中のもの（先の隣の *.mediashelf-partial）を消す。すべて消せたら true。</summary>
    private static bool RemoveCopyPartials(InterruptedOperation operation)
    {
        var ok = true;
        foreach (var partial in operation.Last.Moves.Select(m => m.To + MoveExecutor.PartialSuffix))
        {
            try
            {
                if (Directory.Exists(partial))
                    Directory.Delete(partial, recursive: true);
                else if (File.Exists(partial))
                    File.Delete(partial);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                ok = false;
            }
        }
        return ok;
    }

    private static InterruptedOperation Classify(JournalEntry last)
    {
        var what = last.Operation switch
        {
            "move" => "移動",
            "copy-move" => "別ドライブへの移動",
            "rename" => "名前の変更",
            "recycle" => "ごみ箱への移動",
            "delete" => "完全削除",
            "backup" => "バックアップ先への反映",
            "copy" => "バックアップへのコピー",
            "backup-recycle" => "バックアップ先のごみ箱への移動",
            BackupTrash.Operation => "バックアップ先のごみ箱フォルダーへの移動",
            "duplicate-recycle" => "重複ファイルのごみ箱への移動",
            "backup-delete" => "バックアップ先の完全削除",
            "extract" => "ZIP の展開",
            _ => last.Operation,
        };
        var first = last.Moves.Count > 0 ? Path.GetFileName(last.Moves[0].From) : "";
        var summary = $"{last.AtUtc.ToLocalTime():yyyy/MM/dd HH:mm} の{what}「{first}」" + (last.Moves.Count > 1 ? $"ほか {last.Moves.Count - 1} 個" : "");
        // 名前の変更・ごみ箱・完全削除はルートからの相対パスで書いてあるので、今の状態は再走査で確かめる
        if (last.Moves.Any(m => !Path.IsPathRooted(m.From)))
            return new InterruptedOperation(last, summary, "途中で止まりました。再走査すると今の状態が一覧に反映されます。確かめたら「確認した」を押してください。", false, []);

        var partials = last.Moves.Select(m => m.To + MoveExecutor.PartialSuffix).Where(Exists).ToList();
        var fromCount = last.Moves.Count(m => Exists(m.From));
        var toCount = last.Moves.Count(m => Exists(m.To));
        var all = last.Moves.Count;
        string advice;
        var canCleanUp = false;
        if (partials.Count > 0 && fromCount == all)
        {
            advice = "コピーの途中で止まりました。元のファイルは残っています。「片付ける」で途中のコピーを消します。";
            canCleanUp = true;
        }
        else if (fromCount == all && toCount == 0)
            advice = "始まる前に止まりました。何も変わっていません。";
        else if (last.Operation == "copy" && toCount == all && fromCount == all)
            advice = "コピーは済んでいました（元はそのまま残します）。";
        else if (toCount == all && fromCount == 0)
            advice = "移動は済んでいました。再走査すると一覧に反映されます。";
        else if (last.State == "copied" && toCount == all && fromCount == all)
            advice = "コピーと照合は済み、元も残っています。どちらを残すか確かめてから、不要な方を手で消してください。";
        else
            advice = $"一部だけ済んでいます（元 {fromCount}/{all}・先 {toCount}/{all}" + (partials.Count > 0 ? $"・途中のコピー {partials.Count}" : "") + "）。エクスプローラーで確かめてください。";
        return new InterruptedOperation(last, summary, advice, canCleanUp, partials);
    }

    /// <summary>途中のコピーを消して片付ける（元が残っているときだけ）。消せなかったら理由。</summary>
    public static string? CleanUp(InterruptedOperation operation, OperationJournal journal)
    {
        if (!operation.CanCleanUp)
            return "自動では片付けられません";
        if (operation.Last.Moves.Any(m => !Exists(m.From)))
            return "元のファイルが見つからないので、途中のコピーは消しません";
        var failed = new List<string>();
        foreach (var partial in operation.Partials.Where(p => p.EndsWith(MoveExecutor.PartialSuffix, StringComparison.Ordinal)))
        {
            try
            {
                if (Directory.Exists(partial))
                    Directory.Delete(partial, recursive: true);
                else if (File.Exists(partial))
                    File.Delete(partial);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                failed.Add(partial);
            }
        }
        if (failed.Count > 0)
            return $"途中のコピーを消せませんでした: {string.Join("、", failed)}";
        Resolve(operation, journal, "途中のコピーを消しました");
        return null;
    }

    /// <summary>確かめたことにして一覧から外す（ファイルには触れない）。</summary>
    public static void Resolve(InterruptedOperation operation, OperationJournal journal, string note = "確認しました") =>
        journal.Append(operation.Last with { AtUtc = DateTime.UtcNow, State = "resolved", Error = note });

    private static bool Exists(string path) => File.Exists(path) || Directory.Exists(path);
}
