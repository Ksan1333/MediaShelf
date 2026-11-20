namespace MediaShelf.App.Services;

// ---- 完全バックアップの確認の画面に出す内容（2026-11-20 ユーザー指摘「完全バックアップの確認画面がわかりにくいので、移すとか写す（違い何？）とかを
// 分かりやすく描いてほしい。上の文章もわかりにくい」）----
// 前は 1 組を 1 行の文（「移す 155 件…・写す 143 件…・置き換える…」）で出していた。「移す」と「写す」はどちらも「うつす」と読むので、
// 「コピーする」と「バックアップ先の中で移動する」に言い分け、することごとに色と記号の付いた行（何をするか・件数・大きさ・説明）にする。

/// <summary>確認の画面の 1 行で、何をするか（色と記号を決める）。並びは画面に出す順。</summary>
public enum MirrorAction
{
    /// <summary>バックアップ元からコピーする（バックアップ先にないもの）。</summary>
    Copy,

    /// <summary>名前を変えた・移したものを、バックアップ先の中で移動する（コピーしない）。大文字小文字をそろえるのも同じ色。</summary>
    Move,

    /// <summary>中身が違うものを、バックアップ元のものに置き換える。</summary>
    Replace,

    /// <summary>バックアップ元にないものを、バックアップ先の中のごみ箱フォルダーへ移動する。</summary>
    Trash,

    /// <summary>バックアップ先にないフォルダーを作る。</summary>
    Folder,

    /// <summary>前に止まったときの途中のコピーを消す。</summary>
    Cleanup,

    /// <summary>読めないので比べていない（消さない）。</summary>
    Unreadable,

    /// <summary>同じなので何もしない。</summary>
    Same,
}

/// <summary>確認の画面の 1 行（何をするか・件数・大きさ・説明）。Amount は大きさ（ないものは null）。</summary>
public sealed record MirrorConfirmRow(MirrorAction Action, string Label, string Count, string? Amount, string Explanation)
{
    /// <summary>1 行の文（画面を描けないときに Confirm へ渡す一覧で使う）。</summary>
    public string Line => Amount is null ? $"{Label} {Count}" : $"{Label} {Count}（{Amount}）";
}

/// <summary>
/// 1 組（バックアップ元 → バックアップ先）の確認の内容。Error があれば行えない組（Rows は空）。
/// Warnings は空きが足りないかもしれないなどの注意、Details は 1 件ずつの一覧（「1 件ずつ見る」で開く）。
/// </summary>
public sealed record MirrorConfirmPair(string Source, string Target, string? Error, IReadOnlyList<MirrorConfirmRow> Rows,
    IReadOnlyList<string> Warnings, IReadOnlyList<string> Details)
{
    /// <summary>1 行ずつの文（画面を描けないときに Confirm へ渡す一覧）。</summary>
    public IEnumerable<string> Lines()
    {
        if (Error is not null)
        {
            yield return $"■ {Source} → {Target}: 行えません（{Error}）";
            yield break;
        }
        yield return $"■ {Source} → {Target}";
        if (Rows.Count > 0)
            yield return "　" + string.Join("・", Rows.Select(r => r.Line));
        foreach (var warning in Warnings)
            yield return "　× " + warning;
        foreach (var detail in Details)
            yield return "　" + detail;
    }
}

/// <summary>完全バックアップの確認の画面。CanCancel が false なら、知らせるだけ（「閉じる」だけを出す）。</summary>
public sealed record MirrorConfirmation(string Heading, string Message, IReadOnlyList<MirrorConfirmPair> Pairs, string ConfirmText, bool CanCancel = true)
{
    /// <summary>1 行ずつの文（画面を描けないときに Confirm へ渡す一覧）。</summary>
    public IReadOnlyList<string> Lines => [.. Pairs.SelectMany(p => p.Lines())];
}
