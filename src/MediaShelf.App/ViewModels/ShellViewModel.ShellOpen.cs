using System.ComponentModel;
using System.IO;
using MediaShelf.Core.Platform;

namespace MediaShelf.App.ViewModels;

// ---- 既定のアプリ・エクスプローラーで開く（2026-11-20 フリーズ対策 #3）----
// 開く前にファイル・フォルダーがあるかを確かめるので、止まっている HDD は回り出すまで返らない（起動そのものに時間がかかることもある）。
// 前は画面のスレッドで呼んでいて、その間は画面が止まっていた。確かめと起動は裏で行い、終わったら結果を状態欄に出す。
// Windows のプロパティの画面（IFileOpener.ShowProperties）はこのプロセスの中に出すので、画面のスレッドのまま。
public sealed partial class ShellViewModel
{
    private Task _shellOpen = Task.CompletedTask;

    /// <summary>裏で開いている途中（終わったら完了。テスト用）。</summary>
    public Task ShellOpening => _shellOpen;

    /// <summary>
    /// ファイルを既定のアプリで開く。既定のアプリが MediaShelf 自身なら、アプリの中で開く
    /// （2026-12-23 ユーザー指摘「容量を減らすの元に戻せるもののところをダブルクリックしても開けない」）。
    /// </summary>
    private void OpenFileOrInApp(string path)
    {
        _shellOpen = Open();

        async Task Open()
        {
            var name = Path.GetFileName(path);
            try
            {
                switch (await _drives.QueryAsync(() => _opener.Open(path)))
                {
                    case OpenResult.Opened:
                        StatusText = $"「{name}」を開きました";
                        break;
                    case OpenResult.NotFound:
                        StatusText = $"見つかりません: {path}";
                        break;
                    case OpenResult.SelfAssociated:
                        await OpenFileAsync(path);
                        break;
                    default:
                        StatusText = $"開けませんでした: {path}";
                        break;
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or Win32Exception or InvalidOperationException)
            {
                StatusText = $"開けませんでした: {ex.Message}";
            }
        }
    }

    /// <summary>open を裏で呼び、結果を said で文にして状態欄に出す（テスト・見本の画面はその場で呼ぶ。DriveCache.QueryAsync）。</summary>
    private void OpenInBackground<T>(Func<T> open, Func<T, string> said)
    {
        var run = _drives.QueryAsync(open);
        _shellOpen = Show();

        async Task Show()
        {
            try
            {
                StatusText = said(await run);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or Win32Exception or InvalidOperationException)
            {
                StatusText = $"開けませんでした: {ex.Message}";
            }
        }
    }
}
