namespace MediaShelf.App.Views;

// 設定の画面（SettingsPage）とのつなぎ。画面は初めて開いたときに作るので、作る前に選ばれたまとまりをここで覚えておく。
public partial class ShellView
{
    private string? _settingsPlace;

    /// <summary>ツリー・帯・ほかの画面から、設定の節かその中のまとまりを選んだ。</summary>
    private void ShowSettingsSection(string place)
    {
        if (PageOf(SettingsHost) is SettingsPage page)
            page.Show(place);
        else
            _settingsPlace = place;
    }

    /// <summary>設定の画面を作る前に選ばれていたまとまり（1 回だけ渡す）。</summary>
    internal string? TakeSettingsPlace()
    {
        var place = _settingsPlace;
        _settingsPlace = null;
        return place;
    }

    /// <summary>その節の「詳しい設定」を開く（見本の画面）。</summary>
    internal void OpenSettingsDetails(string section) => (PageOf(SettingsHost) as SettingsPage)?.OpenDetails(section);

    internal void RefreshCollectFolders() => _collect?.RefreshFolders();

    internal void OpenCollectLogin(string url) => _collect?.OpenLogin(url);

    /// <summary>設定で変えた拡張機能を、動いているブラウザーに入れる（サイトの画面をまだ開いていなければ、開いたときに入る）。</summary>
    internal Task<Collect.ExtensionStart> ApplyExtensionsAsync() => _collect?.ApplyExtensionsAsync() ?? Task.FromResult(Collect.ExtensionStart.WhenOpened);

    internal Task OpenExtensionPageAsync(ViewModels.ShellViewModel shell, MediaShelf.Collecting.UsedExtension extension) =>
        EnsureCollect(shell)?.OpenExtensionPageAsync(extension) ?? Task.CompletedTask;
}
