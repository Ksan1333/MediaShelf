using System.Globalization;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using MediaShelf.App.ViewModels;
using MediaShelf.Collecting;

namespace MediaShelf.App.Collect;

/// <summary>
/// サイトの右のダウンロードの欄（2026-12-22 ユーザー希望「ダウンロード画面を消してサイトの右側に欄として出せるように」）。
/// 帯の右端の「届いたもの」で出し入れする。ブラウザの上には重ねられないので、サイトの幅を替える。AI のサイトでは出さない（右の欄に「ダウンロード」がある）。
/// </summary>
public sealed partial class CollectView
{
    const double PageMin = 320, PanelMin = 320, PanelMax = 1000, PanelDefault = 420;

    readonly ColumnDefinition arrivalSide = new();
    readonly ContentControl arrivalHost = new() { Focusable = false };
    readonly GridSplitter arrivalSplitter = new()
    {
        Width = 10, Margin = new Thickness(-13, 0, 3, 0), Background = Brushes.Transparent, ResizeBehavior = GridResizeBehavior.PreviousAndNext, HorizontalAlignment = HorizontalAlignment.Stretch, ToolTip = "ダウンロードの欄の幅",
    };

    Func<DownloadsPage>? createArrivals;
    bool wantsArrivals;

    /// <summary>ダウンロードの欄（まだ作っていなければ null）。</summary>
    internal DownloadsPage? Downloads => arrivalHost.Content as DownloadsPage;

    /// <summary>ダウンロードの欄を出しているか。</summary>
    internal bool IsArrivalPanelOpen => arrivalHost.Visibility == Visibility.Visible;

    /// <summary>届いたものの検索欄（Ctrl+F）。欄を出していなければ null。</summary>
    public TextBox? ArrivalSearch => IsArrivalPanelOpen ? Downloads?.Search : null;

    Grid CreateArrivalPanel(Store store)
    {
        var area = new Grid();
        area.ColumnDefinitions.Add(new ColumnDefinition { MinWidth = PageMin });
        area.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        area.ColumnDefinitions.Add(arrivalSide);
        AutomationProperties.SetName(arrivalSplitter, "ダウンロードの欄の幅");
        arrivalSplitter.DragCompleted += (_, _) => store.SetSetting(SettingKeys.ArrivalPanelWidth, arrivalSide.ActualWidth.ToString("0", CultureInfo.InvariantCulture));
        Grid.SetColumn(arrivalSplitter, 1);
        Grid.SetColumn(arrivalHost, 2);
        area.Children.Add(pageHost);
        area.Children.Add(arrivalSplitter);
        area.Children.Add(arrivalHost);
        wantsArrivals = store.GetSetting(SettingKeys.ArrivalPanel) == "1";
        shell.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(ShellViewModel.WantsDownloads))
                TakeWanted();
        };
        FitArrivalPanel();
        TakeWanted();
        return area;
    }

    /// <summary>ホームのカードなどから「ダウンロード」を頼まれていたら、欄を出す。</summary>
    void TakeWanted()
    {
        if (!shell.WantsDownloads)
            return;
        shell.WantsDownloads = false;
        ShowArrivalPanel(true);
    }

    /// <summary>ダウンロードの欄を出す・閉じる（次に開いたときも同じ）。</summary>
    internal void ShowArrivalPanel(bool open, bool save = true)
    {
        wantsArrivals = open;
        if (save)
            store?.SetSetting(SettingKeys.ArrivalPanel, open ? "1" : "0");
        FitArrivalPanel();
        UpdateBar();
    }

    /// <summary>今の画面に合わせて、ダウンロードの欄を出す・しまう。</summary>
    void FitArrivalPanel()
    {
        var open = wantsArrivals && current.Length > 0 && !IsCreateSite(current);
        if (open)
            arrivalHost.Content ??= createArrivals?.Invoke();
        else if (IsArrivalPanelOpen && arrivalSide.ActualWidth > 0)
            lastPanelWidth = arrivalSide.ActualWidth;
        if (open && IsArrivalPanelOpen && arrivalSide.MaxWidth > 0 && arrivalSide.MinWidth > 0)
            return; // 出している間は、動かした幅のまま
        arrivalHost.Visibility = arrivalSplitter.Visibility = open ? Visibility.Visible : Visibility.Collapsed;
        (arrivalSide.MinWidth, arrivalSide.MaxWidth) = open ? (PanelMin, PanelMax) : (0, 0);
        var width = lastPanelWidth ?? (double.TryParse(store?.GetSetting(SettingKeys.ArrivalPanelWidth), CultureInfo.InvariantCulture, out var saved) ? saved : PanelDefault);
        arrivalSide.Width = new GridLength(open ? Math.Clamp(width, PanelMin, PanelMax) : 0);
    }

    double? lastPanelWidth;

    /// <summary>欄の「作品のページを開く」: 左のサイトの画面で開く。対応していないサイトは、いつものブラウザーで。</summary>
    void OpenBeside(string url)
    {
        if (SiteList.FirstOrDefault(s => SitePage.IsUrlOf(s.Source, url)).Name is not { } name)
        {
            Create.CreatePages.OpenUrl(url);
            SetStatus("いつものブラウザーで開きました：" + url);
            return;
        }
        Select(name);
        Site?.Open(url);
    }
}
