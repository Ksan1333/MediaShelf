using MediaShelf.Core.Catalog;

namespace MediaShelf.App.ViewModels;

/// <summary>バックアップの画面の先頭に出す今の状態。</summary>
public sealed record BackupState(string Title, string Detail, bool NeedsAttention);

// v1.8.0（2026-11-09 ユーザー指摘「バックアップの UIUX がわかりにくすぎる」）: 画面の先頭で今の状態と次にすることが分かるようにした。
// 中身を比べるまで「揃っている」とは言えないので、分かっていることだけを書く。
public sealed partial class ShellViewModel
{
    /// <summary>登録の数と問題の数から、画面の先頭の文を決める。先に手当てが要るものから出す。</summary>
    public static BackupState DescribeBackup(int mirrors, int problems, int offline, int partial, int? awayDays = null)
    {
        if (mirrors == 0)
            return new("バックアップ先がまだありません", "「＋ 足す…」で、バックアップ元とバックアップ先を決めてください。", true);
        if (problems > 0)
            return new($"中身が合わないファイルが {problems:N0} 件あります", "下の一覧で確かめてください。どちらが正しいかはアプリには分からないので、自動では直しません。", true);
        if (awayDays is { } days)
            return new($"別の場所のコピーが {days:N0} 日前のままです", "持ち帰ってつなぐと、そろえるかを、左の一覧の下の「知らせ」で聞きます。", true);
        if (offline > 0)
            return new($"{offline:N0} 組のドライブがつながっていません", "つなぐまで、その組は行えません。", true);
        if (partial > 0)
            return new($"{partial:N0} 組は前回 一部できませんでした", "下の行で内訳を確かめて、もう一度「実行…」を押してください。", true);
        return new($"完全バックアップ {mirrors:N0} 組を登録しています", "行うのは押したときだけです。全体を確かめるときは「すべてバックアップ」を押してください。", false);
    }

    private BackupState CurrentBackupState => DescribeBackup(Mirrors.Count, MirrorProblemCount, Mirrors.Count(m => !m.IsConnected && !m.IsAway),
        Mirrors.Count(m => m.LastRun?.State == BackupRun.Partial), BackupPlaceCards.Where(c => c.IsOld).Max(c => c.AwayDays));

    public string BackupStateTitle => CurrentBackupState.Title;

    public string BackupStateDetail => CurrentBackupState.Detail;

    public bool BackupNeedsAttention => CurrentBackupState.NeedsAttention;

    /// <summary>1 つの組の最後の実行（2026-11-09 ユーザー希望「バックアップをいつ実行したかわかるようにしてほしい」）。</summary>
    public static string DescribeRun(BackupRun? run, DateTime nowUtc)
    {
        if (run is null)
            return "実行の記録はまだありません";
        var result = run.State switch
        {
            BackupRun.Partial => "・一部できませんでした" + (run.Detail is { } detail ? $": {detail}" : ""),
            BackupRun.Cancelled => "・中止しました",
            _ => "",
        };
        return $"最後の実行: {run.AtUtc.ToLocalTime():yyyy/MM/dd HH:mm}（{Ago(nowUtc - run.AtUtc)}{result}）";
    }

    /// <summary>1 つの組の中身の照合。すべて読み比べて何もなかったときだけ「問題なし」と言う。</summary>
    public static string DescribeVerify(MirrorVerification? verification, int problems, DateTime nowUtc)
    {
        var found = problems > 0 ? $"・合わない {problems:N0} 件" : "";
        if (verification is null)
            return "中身の照合: まだしていません";
        if (verification.IsPaused)
            return $"中身の照合: 途中です（次は続きから行います{found}）";
        if (verification.AtUtc is not { } at)
            return "中身の照合: まだしていません";
        var result = verification.State == BackupRun.Partial
            ? $"{found}・照合していないものあり: {verification.Detail}"
            : problems > 0 ? found : "・問題なし";
        return $"中身の照合: {at.ToLocalTime():yyyy/MM/dd HH:mm}（{Ago(nowUtc - at)}{result}）";
    }

    /// <summary>画面の先頭の文: いちばん新しい実行と、記録のない組の数。組がなければ空。</summary>
    public static string DescribeLastRun(IReadOnlyList<BackupRun?> runs, DateTime nowUtc)
    {
        if (runs.Count == 0)
            return "";
        var latest = runs.OfType<BackupRun>().MaxBy(r => r.AtUtc);
        var without = runs.Count(r => r is null);
        return DescribeRun(latest, nowUtc) + (latest is not null && without > 0 ? $"　記録のないもの {without:N0} 件" : "");
    }

    private static string Ago(TimeSpan elapsed) =>
        elapsed.TotalMinutes < 1 ? "たった今"
        : elapsed.TotalHours < 1 ? $"{(int)elapsed.TotalMinutes} 分前"
        : elapsed.TotalDays < 1 ? $"{(int)elapsed.TotalHours} 時間前"
        : $"{(int)elapsed.TotalDays:N0} 日前";

    public string BackupLastRunText => DescribeLastRun(Mirrors.Select(m => m.LastRun).ToList(), DateTime.UtcNow);

    public bool HasBackupLastRunText => Mirrors.Count > 0;

    private void RaiseBackupState()
    {
        foreach (var name in new[]
                 {
                     nameof(BackupStateTitle), nameof(BackupStateDetail), nameof(BackupNeedsAttention), nameof(BackupLastRunText), nameof(HasBackupLastRunText),
                     nameof(HasMirrorProblems), nameof(MirrorProblemsHeading), nameof(MirrorProblemsNote),
                 })
            OnPropertyChanged(name);
        RaiseBackupTree();
    }
}
