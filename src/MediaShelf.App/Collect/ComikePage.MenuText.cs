using System.Windows;
using System.Windows.Media;
using CommunityToolkit.Mvvm.ComponentModel;
using MediaShelf.App.Services;
using MediaShelf.Collecting;
using MediaShelf.Reading;

namespace MediaShelf.App.Collect;

/// <summary>お品書きの絵か投稿の文から読んだ品物 1 つ（名前と値段は、入れる前に直せる）。</summary>
public sealed partial class ComikeMenuPick(string name, int price, ImageSource? picture = null) : ObservableObject
{
    public ImageSource? Picture => picture;

    /// <summary>買うものに入れる 1 行（選んでいない・名前がないなら null）。</summary>
    internal string? Line => IsChecked && Name.Trim().Length > 0 ? ComikeMenuText.Line(Name, (int?)ComikePage.Digits(Price)) : null;

    [ObservableProperty]
    public partial bool IsChecked { get; set; }

    [ObservableProperty]
    public partial string Name { get; set; } = name;

    [ObservableProperty]
    public partial string Price { get; set; } = price.ToString(System.Globalization.CultureInfo.InvariantCulture);
}

/// <summary>お品書きの読み取り（2026-12-27 ユーザー希望）：入れたお品書きの絵から名前と値段を読み、選んだものを「買うもの」に足す。</summary>
public partial class ComikePage
{
    int menuTextVersion;

    /// <summary>読む処理（テストで待つため）。</summary>
    internal Task MenuTextTask { get; private set; } = Task.CompletedTask;

    internal IReadOnlyList<ComikeMenuPick> MenuPickList { get; private set; } = [];

    void OnReadMenu(object sender, RoutedEventArgs e) => MenuTextTask = ReadMenuAsync();

    async Task ReadMenuAsync()
    {
        if (selected is not { } entry)
            return;
        CloseMenuText();
        var (version, from) = (menuTextVersion, files);
        ReadMenuButton.IsEnabled = false;
        MenuTextPane.Visibility = Visibility.Visible;
        MenuTextNote.Text = "お品書きを読んでいます…";
        string? problem = null;
        IReadOnlyList<MenuItemRead> read = [];
        try
        {
            read = await Run<IReadOnlyList<MenuItemRead>>(() => WindowsTextReader.Create() is { } reader
                ? [.. from.PicturesOf(ComikePictureKind.Menu, entry.Circle.Id).SelectMany(p => MenuReader.Read(reader, p))] : throw new NotSupportedException());
        }
        catch (NotSupportedException) { problem = "Windows に日本語の読み取りが入っていません。Windows の設定の「言語と地域」で日本語を足すと使えます。"; }
        catch (ReadingException ex) { problem = ex.Message; }
        if (version != menuTextVersion)
            return; // 読んでいる間に、ほかのサークルへ移った
        ReadMenuButton.IsEnabled = true;
        MenuPickList = [.. read.Select(r => new ComikeMenuPick(r.Item.Name, r.Item.Price, r.Picture))];
        foreach (var pick in MenuPickList)
            pick.PropertyChanged += (_, _) => ShowMenuPicks();
        MenuPicks.ItemsSource = MenuPickList;
        MenuTextNote.Text = problem ?? (read.Count == 0 ? "値段を見つけられませんでした。飾り文字や手書きの字は読めないことがあります。"
            : "買うものを選んでください。読み違えることがあるので、絵と違う所は直してください。");
        ShowMenuPicks();
        _ = Dispatcher.BeginInvoke(() => MenuTextPane.BringIntoView(), System.Windows.Threading.DispatcherPriority.Loaded); // 下に隠れるので、見える所まで送る
    }

    void ShowMenuPicks()
    {
        var count = MenuPickList.Count(p => p.IsChecked);
        MenuPicksAdd.Visibility = MenuPickList.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        MenuPicksAdd.IsEnabled = count > 0;
        MenuPicksAdd.Content = count > 0 ? $"{count} つを買うものに入れる" : "買うものに入れる";
    }

    void OnAddMenuPicks(object sender, RoutedEventArgs e)
    {
        if (selected is not { IsFavorite: true } entry)
            return;
        SaveMemo(); // 書いている途中の文のあとに足す
        var lines = MenuPickList.Select(p => p.Line).OfType<string>().ToList();
        AddBuys(entry, lines);
        CloseMenuText();
        status($"「{entry.Name}」の買うものに {lines.Count} つ入れました。");
    }

    void AddBuys(ComikeEntry entry, IEnumerable<string> lines) =>
        SetBuys(entry, string.Join('\n', new[] { entry.Buys ?? "" }.Where(t => t.Length > 0).Concat(lines)));

    void OnCloseMenuText(object sender, RoutedEventArgs e) => CloseMenuText();

    /// <summary>読んだものをしまう（ほかのサークルを選んだときも）。</summary>
    void CloseMenuText()
    {
        menuTextVersion++;
        MenuPickList = [];
        MenuPicks.ItemsSource = null;
        MenuTextPane.Visibility = Visibility.Collapsed;
        ReadMenuButton.IsEnabled = selected is { } entry && Has(entry, ComikePictureKind.Menu);
    }
}
