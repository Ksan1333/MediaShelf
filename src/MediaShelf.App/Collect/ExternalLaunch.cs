using Microsoft.Web.WebView2.Core;

namespace MediaShelf.App.Collect;

/// <summary>
/// ページから外のアプリ（「microsoft-edge:」などで開くブラウザーなど）を起動させない（2026-11-13 ユーザーの報告
/// 「勝手にタブがいっぱいひらかれる（海外のエロサイトの広告みたいなの）」「アーティストを設定してたら急にでてきた」）。
/// 広告の中には、ポップアップを止められると、外のブラウザーを開く URL に移ってアプリの外へ広告を出すものがある。
/// </summary>
public static class ExternalLaunch
{
    /// <summary>見えない画面（作者のアイコン探し・保存用）：外のアプリは一切開かない（確認の画面も出さない）。</summary>
    public static void BlockAll(CoreWebView2 core) => core.LaunchingExternalUriScheme += (_, a) => a.Cancel = true;

    /// <summary>見える画面：利用者が押したときだけ（WebView2 の確認の画面を出す）。ページが勝手に開こうとしたものは止める。</summary>
    public static void OnlyWhenClicked(CoreWebView2 core) => core.LaunchingExternalUriScheme += (_, a) =>
    {
        if (!a.IsUserInitiated)
            a.Cancel = true;
    };
}
