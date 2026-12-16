using System.Windows;
using System.Windows.Controls;
using MediaShelf.App.Create;
using MediaShelf.App.ViewModels;

namespace MediaShelf.App.Views;

// 作るの画面（2026-12-16。Kiln の統合）。画面は窓ごとに、初めて開いたときに作る。データと生成エンジンは全部の窓で 1 つ（CreateHub）。
public partial class ShellView
{
    private readonly Dictionary<string, ICreatePage> _createPages = [];
    private ICreatePage? _createPage;

    internal TextBox? CreateSearchBox => _createPage?.Search;

    /// <summary>今出している作るの画面（見本の画面・テスト）。</summary>
    internal ICreatePage? CreatePage => _createPage;

    private void ShowCreate(ShellViewModel shell)
    {
        if (shell.CreatePageName is not { } name)
        {
            LeaveCreate();
            return;
        }
        if (shell.Create is not { } hub)
        {
            CreateHost.Content = new TextBlock
            {
                Text = "この画面では「作る」を使えません。",
                FontSize = 14,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
            };
            return;
        }
        if (!_createPages.TryGetValue(name, out var page))
            page = _createPages[name] = CreatePages.Make(name, shell, hub);
        if (ReferenceEquals(page, _createPage))
            return;
        if (_createPage is null)
            hub.Watch(true);
        _createPage?.OnHidden();
        _createPage = page;
        Detach(page.Search);
        Detach(page.Tools);
        CreateSearchHost.Content = page.Search;
        CreateToolsHost.Content = page.Tools;
        shell.CreateCountText = "";
        CreateHost.Content = page;
        HeatCardHost.Content ??= new HeatCard(shell, hub);
        page.OnShown();
    }

    private bool _createSettingsReady;

    /// <summary>設定の「作る」の節。生成の記録がまだないうちに作ったものは、用意ができたら作り直す。</summary>
    private void ShowCreateSettings(ShellViewModel shell)
    {
        if (shell.Create is not { } hub || CreateSettingsHost.Children.Count > 0 && _createSettingsReady == hub.IsReady)
            return;
        _createSettingsReady = hub.IsReady;
        CreateSettingsHost.Children.Clear();
        if (!CreateSettingsHost.Resources.Contains("Field"))
            CreateSettingsHost.Resources.MergedDictionaries.Add(new ResourceDictionary { Source = new Uri("/MediaShelf;component/Create/CreateParts.xaml", UriKind.Relative) });
        foreach (var group in new CreateSettings(CreateSettingsHost, shell, hub).Groups)
            CreateSettingsHost.Children.Add(group);
    }

    /// <summary>画面の中に書いた検索欄・アイコンを、窓の最上段へ移せるように外す。</summary>
    private static void Detach(FrameworkElement? part)
    {
        if (part?.Parent is Panel panel)
            panel.Children.Remove(part);
        else if (part?.Parent is ContentControl host)
            host.Content = null;
    }

    private void LeaveCreate()
    {
        if (_createPage is null)
            return;
        _createPage.OnHidden();
        _createPage = null;
        (DataContext as ShellViewModel)?.Create?.Watch(false);
    }

    private void CloseCreate()
    {
        LeaveCreate();
        foreach (var page in _createPages.Values)
            page.Close();
        _createPages.Clear();
        (HeatCardHost.Content as HeatCard)?.Close();
        HeatCardHost.Content = null;
    }
}
