using System.Text.RegularExpressions;

namespace MediaShelf.Collecting;

/// <summary>yt-dlp のエラーの種類。</summary>
public enum YtDlpFailureKind
{
    /// <summary>何度やっても取れない（権利者のブロック・地域制限・非公開・削除など）。完了扱いにして別に管理する。</summary>
    Unavailable,
    /// <summary>ログイン（cookie）があれば取れる見込みがある（年齢制限・メンバー限定）。</summary>
    LoginRequired,
    /// <summary>通信エラーなど、時間をおいて再試行すれば取れるかもしれないもの。</summary>
    Other,
    /// <summary>YouTube から一時的に制限されている（ボット判定・429）。続けると悪化するので、YouTube の保存を一時停止する。</summary>
    Blocked,
}

/// <param name="Deleted">削除済み（もう戻らない）。archive に記録して、以後は候補に出さない。</param>
public sealed record YtDlpFailure(YtDlpFailureKind Kind, string Message, bool Deleted = false);

/// <summary>yt-dlp の英語のエラーを、種類の判定と日本語の説明に置き換える。</summary>
public static partial class YtDlpErrors
{
    /// <param name="error">yt-dlp の「ERROR:」以降の文字列。</param>
    /// <param name="usedCookies">cookie を渡して実行したか。</param>
    public static YtDlpFailure Classify(string error, bool usedCookies)
    {
        var text = Prefix().Replace(error.Trim(), "");
        bool Has(string s) => text.Contains(s, StringComparison.OrdinalIgnoreCase);
        YtDlpFailure Gone(string m) => new(YtDlpFailureKind.Unavailable, m);
        YtDlpFailure Retry(string m) => new(YtDlpFailureKind.Other, m);

        if (DiskSpace.IsDiskFullMessage(text))
            return Retry("保存先の空き容量が足りません。空きを作ってから再試行してください");

        // ── cookie を読めなかった（設定の問題なので完了扱いにしない）
        if (Has("cookies database") || Has("cookie database") || Has("DPAPI") || Has("decrypt") && Has("cookie"))
            return Retry("ブラウザの cookie を読めませんでした。Chrome・Edge は起動中や暗号化のため読めないことがあります。"
                + "Firefox か cookies.txt に切り替えてください。（" + text + "）");
        if (Has("cookies file") || Has("cookiefile") || Has("does not look like a Netscape format"))
            return Retry("cookies.txt を読めませんでした。Netscape 形式で書き出したファイルを指定してください。");

        // ── 何度やっても取れないもの
        if (Claimed().Match(text) is { Success: true } m)
            return Gone($"権利者（{m.Groups[1].Value.Trim()}）の申し立てにより、この地域では見られません");
        if (Has("copyright"))
            return Gone("著作権の申し立てにより見られません");
        if (Has("in your country") || Has("not available in your location") || Has("geo restrict") || Has("geo-restrict"))
            return Gone("地域制限のため、この地域では見られません");
        if (Has("Private video"))
            return Gone("非公開の動画です");
        if (Has("account associated with this video has been terminated"))
            return Gone("投稿者のアカウントが停止されています") with { Deleted = true };
        if (Has("removed by the uploader") || Has("has been removed") || Has("violating YouTube"))
            return Gone("削除された動画です") with { Deleted = true };

        // ── ログインすれば取れるもの
        if (Has("confirm your age") || Has("age-restricted") || Has("age restricted") || Has("inappropriate for some users"))
            return new(YtDlpFailureKind.LoginRequired, usedCookies
                ? "年齢制限：cookie を渡しましたが見られませんでした（ログイン切れか、アカウントの年齢確認が済んでいない可能性があります）"
                : "年齢制限：「設定」の「YouTube のログイン（cookie）」を設定すると保存できます");
        if (Has("members-only") || Has("members only") || Has("join this channel"))
            return usedCookies
                ? Gone("メンバー限定の動画です（ログイン中のアカウントはメンバーではありません）")
                : new(YtDlpFailureKind.LoginRequired, "メンバー限定：メンバーのアカウントの cookie を設定すると保存できます");
        if (Has("not a bot"))
            // 2026-12-06: ログインしていないと、回線（IP）によっては1本目から出る。ログインの cookie を渡すと通ることが多いので、その設定へ案内する
            return new(YtDlpFailureKind.Blocked, usedCookies
                ? "YouTube にボットと判定されました。ログインが切れていることがあるので、「設定」の「YouTube のログイン（cookie）」でログインし直すか、数時間おいてから「再開」してください"
                : "YouTube にボットと判定されました。「設定」の「YouTube のログイン（cookie）」で「MediaShelf のブラウザ」を選び、「YouTube にログイン」でログインしてから「再開」してください");

        // ── 一時的なもの
        if (Has("Premieres in") || Has("live event will begin") || Has("This live event") || Has("is upcoming"))
            return Retry("プレミア公開・ライブの開始前です");
        if (Has("HTTP Error 429") || Has("Too Many Requests"))
            return new(YtDlpFailureKind.Blocked, "アクセスが多すぎるため、YouTube から一時的に制限されています（429）。数時間おいてから「再開」してください");
        if (Has("HTTP Error 403"))
            return Retry("アクセスを拒否されました（403）。yt-dlp を「設定」で更新してから再試行してください");
        if (Has("Unable to download") || Has("getaddrinfo") || Has("timed out") || Has("Connection") || Has("network"))
            return Retry("通信エラーです。接続を確認して再試行してください（" + text + "）");
        if (Has("ffmpeg") || Has("ffprobe"))
            return Retry("ffmpeg が見つからないか、処理に失敗しました。設定の「集める」の「yt-dlp と ffmpeg を自動で入手」を試してください（" + text + "）");
        if (Has("Requested format is not available"))
            // 2026-12-01: yt-dlp が古くて YouTube の暗号を解けないとき（Node.js はあっても）がいちばん多かったので、まず更新を勧める
            return Retry("保存できる画質が見つかりませんでした。yt-dlp が古いと起きるので、YouTube の画面の「yt-dlp を更新」で最新にしてから「再開」してください（それでも出るときは、YouTube の制限中か、Node.js が入っていない可能性があります）");

        // ── 上の具体的な理由に当たらない「見られません」
        if (Has("Video unavailable") || Has("This video is not available") || Has("video is unavailable"))
            return Gone("この動画は見られません（削除・非公開・地域制限など）");

        return Retry(text);
    }

    /// <summary>先頭の「[youtube] 動画ID: 」を取り除く。</summary>
    [GeneratedRegex(@"^\[[^\]]+\]\s*[\w-]+:\s*")]
    private static partial Regex Prefix();

    [GeneratedRegex(@"claimed content by (.+?)\.?$", RegexOptions.IgnoreCase)]
    private static partial Regex Claimed();
}
