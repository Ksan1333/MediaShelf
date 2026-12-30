using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using MediaShelf.Collecting;

namespace MediaShelf.App.Collect;

/// <summary>「買えた・買えなかった」と、出した金額・委託の欄（詳しい欄と、大きく見る画面）。</summary>
public partial class ComikeResultBox : UserControl
{
    ComikeEntry? entry;
    bool filling;

    public ComikeResultBox() => InitializeComponent();

    /// <summary>付けた・直した。</summary>
    internal event Action<ComikeEntry, ComikeResult>? Changed;

    internal event Action<ComikeEntry>? VisitedPressed;
    internal event Action<ComikeSite>? ShopOpened;

    /// <summary>金額を入れ終えた（Enter）。</summary>
    internal event Action? Finished;

    internal void Show(ComikeEntry shown)
    {
        var same = ReferenceEquals(shown, entry);
        entry = shown;
        var result = shown.Result;
        var (bought, missed) = (result.Outcome == ComikeOutcome.Bought, result.Outcome == ComikeOutcome.Missed);
        (BoughtButton.IsChecked, MissedButton.IsChecked, VisitedButton.IsChecked) = (bought, missed, shown.IsVisited);
        // お気に入りでないサークルと、追加で買ったサークルは、買うつもりではなかったので「買えなかった」がない
        MissedButton.Visibility = VisitedButton.Visibility = shown.Priority is null or ComikePriority.Extra ? Visibility.Collapsed : Visibility.Visible;
        BoughtButton.Content = shown.IsFavorite ? "✓ 買えた" : "＋ 追加で買った";
        BoughtButton.ToolTip = shown.Priority switch
        {
            null => "お気に入りに入れていなかったが、買った。出した金額の欄が出て、その日の合計に入る",
            ComikePriority.Extra => "買えた。もう一度押すと、追加で買ったサークルから外す",
            _ => "買えた。出した金額の欄が出て、回ったことにもなる。もう一度押すと外す",
        };
        VisitedButton.Content = shown.VisitedText;
        (ConsignedYes.IsChecked, ConsignedNo.IsChecked, SkipButton.IsChecked, GotButton.IsChecked) = (result.Consigned == true, result.Consigned == false, result.Skip, result.Got);
        PaidPane.Visibility = bought ? Visibility.Visible : Visibility.Collapsed;
        MissedPane.Visibility = missed ? Visibility.Visible : Visibility.Collapsed;
        var shops = result is { IsMissing: true, Consigned: not false } ? ShopsOf(shown.Circle).ToList() : [];
        ShopPane.Visibility = shops.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        ShopNote.Text = shown.HasShopWork ? "店に、このサークルの商品が載っています（新刊かどうかは、開いて確かめてください）" : "一覧には、店の商品が載っていません。店で探せます";
        Shops.ItemsSource = shops;
        var old = ComikeResult.ItemsOf(shown.Buys);
        OldText.Visibility = old.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        OldText.Text = "前に書いた買うもの：" + string.Join("・", old.Select(b => string.Join(' ', new[] { b.Name, b.Count > 1 ? $"×{b.Count}" : "", b.Total is { } total ? ComikeBuys.Yen(total) : "" }.Where(t => t.Length > 0))));
        if (same && PaidBox.IsKeyboardFocusWithin)
            return; // 入れている途中の数を、書き換えない
        var text = result.Paid?.ToString(CultureInfo.InvariantCulture) ?? "";
        if (!same || PaidBox.Text != text)
        {
            filling = true;
            PaidBox.Text = text;
            filling = false;
            PaidBox.IsUndoEnabled = false; // Ctrl+Z で、前のサークルの金額に戻らないように、記録を消す
            PaidBox.IsUndoEnabled = true;
        }
        ShowNote();
    }

    /// <summary>入れている途中の金額を入れる（ほかのサークルへ移る・閉じる前にも）。</summary>
    internal void Commit()
    {
        if (entry is not { IsFavorite: true, Result: { Outcome: ComikeOutcome.Bought } result } now || Paid is not (true, var paid) || paid == result.Paid)
            return;
        Changed?.Invoke(now, result with { Paid = paid });
    }

    /// <summary>金額の欄（空なら null。数として読めなければ Ok は false）。</summary>
    (bool Ok, long? Yen) Paid => PaidBox.Text.Trim().Length == 0 ? (true, null) : ComikePage.Digits(PaidBox.Text) is { } yen ? (true, yen) : (false, null);

    void ShowNote() => PaidNote.Text = Paid is (false, _) ? "数字で入れてください" : PaidBox.Text.Trim().Length == 0 ? "あとからでも入れられます" : "";

    /// <summary>「買えた」：回ったことにして、続けて金額を入れられるようにする。</summary>
    void OnBought(object sender, RoutedEventArgs e)
    {
        Turn(ComikeOutcome.Bought);
        AskPrice();
    }

    /// <summary>出した金額を、続けて入れられるようにする。</summary>
    internal void AskPrice()
    {
        if (entry?.Result.Outcome != ComikeOutcome.Bought)
            return;
        PaidBox.UpdateLayout();
        PaidBox.Focus();
        PaidBox.SelectAll();
    }

    void OnMissed(object sender, RoutedEventArgs e) => Turn(ComikeOutcome.Missed);

    void Turn(ComikeOutcome outcome)
    {
        if (entry is { } now)
            Changed?.Invoke(now, now.Result.Outcome == outcome ? ComikeResult.None : new ComikeResult(outcome));
    }

    void OnVisited(object sender, RoutedEventArgs e)
    {
        if (entry is { } now)
            VisitedPressed?.Invoke(now);
    }

    void OnConsigned(object sender, RoutedEventArgs e)
    {
        var yes = ReferenceEquals(sender, ConsignedYes);
        if (entry is { } now)
            Changed?.Invoke(now, now.Result with { Consigned = ((ToggleButton)sender).IsChecked == true ? yes : null, Skip = false });
    }

    /// <summary>「買わない」：委託も、あとで手に入れたかも、もう関わりがない。</summary>
    void OnSkip(object sender, RoutedEventArgs e)
    {
        if (entry is { } now)
            Changed?.Invoke(now, new ComikeResult(ComikeOutcome.Missed, Skip: !now.Result.Skip));
    }

    void OnGot(object sender, RoutedEventArgs e)
    {
        if (entry is { } now)
            Changed?.Invoke(now, now.Result with { Got = !now.Result.Got, Skip = false });
    }

    void OnShop(object sender, RoutedEventArgs e)
    {
        if (((FrameworkElement)sender).DataContext is ComikeSite site)
            ShopOpened?.Invoke(site);
    }

    void OnPaidChanged(object sender, TextChangedEventArgs e)
    {
        if (!filling && IsInitialized)
            ShowNote();
    }

    void OnPaidLostFocus(object sender, KeyboardFocusChangedEventArgs e) => Commit();

    void OnPaidKey(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter)
            return;
        e.Handled = true;
        Commit();
        if (Paid.Ok)
            Finished?.Invoke();
    }

    /// <summary>委託先：一覧に載っている店の商品のページと、サークル名で探すページ。</summary>
    internal static IEnumerable<ComikeSite> ShopsOf(ComikeCircle circle) =>
        circle.Works.Where(w => Comike.IsShop(w.Site)).Select(w => new ComikeSite("mail", $"{Comike.SiteName(w.Site)}の商品", w.Url))
            .Concat(MediaShelf.Collecting.Shops.MailSearches(circle.Name, circle.Adult).Select(s => new ComikeSite("mail", $"{s.Name}{(char.IsAscii(s.Name[^1]) ? " " : "")}で探す", s.Url)));
}
