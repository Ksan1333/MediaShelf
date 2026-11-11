using System.Net;

namespace MediaShelf.Collecting;

/// <summary>
/// 一時的な失敗のやり直し（2026-11-12 ユーザー指摘「pawchive が定期的に見つかりませんでした（削除された可能性があります）と出るが、エラーを再度 DL するとうまくいく」）。
/// Pawchive は、ある投稿やファイルを一瞬だけ 404 で返すことがある（配信元の切り替わりなど）。404・サイト側のエラー（5xx）・つながらない・時間切れは、
/// 少し待って何度かやり直す。混み合っている（429）は呼び出し側でサイトごと一時停止するので、やり直さない。
/// </summary>
public static class TransientRetry
{
    /// <summary>やり直す前に待つ時間（1 回目のあと・2 回目のあと）。</summary>
    public static readonly IReadOnlyList<TimeSpan> Delays = [TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(6)];

    /// <summary>やり直せば通るかもしれない状態か。</summary>
    public static bool IsTransient(Exception ex, CancellationToken ct) => !ct.IsCancellationRequested && ex switch
    {
        HttpRequestException { StatusCode: null } => true, // つながらない・途中で切れた
        HttpRequestException { StatusCode: HttpStatusCode.NotFound } => true,
        HttpRequestException { StatusCode: { } code } => (int)code >= 500,
        TaskCanceledException => true, // 時間切れ（キャンセルではない）
        IOException { InnerException: not null } => true, // 受け取りの途中で切れた
        _ => false,
    };

    /// <summary>action を行い、一時的な失敗なら <see cref="Delays"/> だけ待ってやり直す。最後の失敗はそのまま投げる。</summary>
    /// <param name="retrying">やり直す前に呼ぶ（何回目のやり直しか）。表示用。</param>
    public static async Task<T> RunAsync<T>(Func<Task<T>> action, CancellationToken ct, Action<int>? retrying = null, IReadOnlyList<TimeSpan>? delays = null)
    {
        delays ??= Delays;
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                return await action();
            }
            catch (Exception ex) when (attempt < delays.Count && IsTransient(ex, ct))
            {
                retrying?.Invoke(attempt + 1);
                await Task.Delay(delays[attempt], ct);
            }
        }
    }

    /// <inheritdoc cref="RunAsync{T}(Func{Task{T}}, CancellationToken, Action{int}?, IReadOnlyList{TimeSpan}?)"/>
    public static Task RunAsync(Func<Task> action, CancellationToken ct, Action<int>? retrying = null, IReadOnlyList<TimeSpan>? delays = null) =>
        RunAsync(async () => { await action(); return true; }, ct, retrying, delays);
}
