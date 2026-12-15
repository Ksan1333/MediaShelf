namespace MediaShelf.App.ViewModels;

/// <summary>
/// サイトの画面のブラウザ（2026-12-16）。窓の最上段の ← → ⟳ は、サイトの画面を出している窓では、開いているページの戻る・進む・読み直すになる。
/// 中身は集めるの画面（Collect/CollectView）。画面はアプリに 1 つなので、出している窓の <see cref="ShellViewModel.SiteBrowser"/> にだけ入れる。
/// </summary>
public interface ISiteBrowser
{
    /// <summary>サイトの帯と URL の欄を出せるか（集めるを始めるまでは案内だけなので false）。</summary>
    bool IsReady { get; }

    bool CanGoBack { get; }

    bool CanGoForward { get; }

    bool CanReload { get; }

    /// <summary>上のどれかが変わった。</summary>
    event Action? BrowserChanged;

    void GoBack();

    void GoForward();

    void Reload();
}
