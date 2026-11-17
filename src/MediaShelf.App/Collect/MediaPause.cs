using MediaShelf.Collecting;
namespace MediaShelf.App.Collect;

/// <summary>
/// 他の画面に切り替えたら、そのページの動画・音声を止める。
/// サイトの画面は隠れてもしばらく動いている（2026-11-17 から、少したったら眠らせる。WebViewSleep）ので、何もしないと再生が続いてしまう。
/// 画面を切り替えるとブラウザがページを「非表示」にするので、それをきっかけに止める。
/// このスクリプトはプレーヤーの枠（別サイトの iframe）の中にも入るので、埋め込みのプレーヤーも止まる。
/// </summary>
public static class MediaPause
{
    public const string Script = """
        (() => {
          document.addEventListener('visibilitychange', () => {
            if (!document.hidden) return;
            for (const m of document.querySelectorAll('video, audio')) { try { if (!m.paused) m.pause(); } catch { } }
          });
        })();
        """;
}
