using System.Windows;
using System.Windows.Input;
using System.Windows.Threading;
using MediaShelf.App.Collect;
using MediaShelf.App.ViewModels;

namespace MediaShelf.App.Views;

/// <summary>
/// サイトのブラウザは別の窓なので、上に重ねた WPF の部品より必ず前に描かれる。画面に何かを重ねるときは、ここでブラウザに場所を空けさせる（<see cref="BrowserFrame"/>）。
/// 全体に重ねるもの（動画・ビューア・名前の変更の幕・音声のシート）ではブラウザを隠し、下の端に重ねるもの（進み具合のパネル・ドラッグの案内）ではその高さだけ短くする。
/// </summary>
public partial class ShellView
{
    /// <summary>読み込み中の印の、上からの位置（ふだん・ブラウザの画面では上の帯に重ねる）。</summary>
    private const double PillTop = 56, PillTopOverBar = 10;

    private void InitCovers()
    {
        AudioSheet.OutChanged += UpdateCovers;
        foreach (var part in new FrameworkElement[] { Activity.Card, ExternalDropPill })
        {
            part.IsVisibleChanged += (_, _) => UpdateBottomRoom();
            part.SizeChanged += (_, _) => UpdateBottomRoom();
        }
        Status.SizeChanged += (_, _) => UpdateBottomRoom();
    }

    /// <summary>一覧の画面を、すっかり覆っているか（ギャラリーと並べているときは、右の列に出るので覆わない）。</summary>
    private bool IsMainCovered => AudioSheet.IsOut
        || DataContext is ShellViewModel { IsMediaListVisible: true } shell && (_viewerFullScreen || !shell.IsSplitShown);

    private void UpdateCovers()
    {
        if (IsMainCovered)
        {
            if (CollectHost.IsKeyboardFocusWithin || ComikeHost.IsKeyboardFocusWithin)
                Keyboard.ClearFocus(); // 隠すページに、動画やビューアのキーを取られないように
            SetCovered(true);
        }
        else
        {
            // 次の作品へ移るときは閉じてすぐ開くので、その間にページを見せない
            Dispatcher.BeginInvoke(() =>
            {
                if (!IsMainCovered)
                    SetCovered(false);
            }, DispatcherPriority.Background);
        }
    }

    private void SetCovered(bool covered)
    {
        BrowserFrame.SetIsCovered(CollectHost, covered);
        BrowserFrame.SetIsCovered(ComikeHost, covered);
    }

    private void UpdateBottomRoom()
    {
        var top = Math.Max(Top(Activity.Card), Top(ExternalDropPill));
        var room = top > 0 ? Math.Max(0, top + 8 - MainContent.Margin.Bottom - Status.ActualHeight) : 0;
        BrowserFrame.SetBottomRoom(CollectHost, room);
        BrowserFrame.SetBottomRoom(ComikeHost, room);

        // 下の端から、部品の上の端まで
        static double Top(FrameworkElement part) => part.IsVisible ? part.ActualHeight + part.Margin.Bottom : 0;
    }

    private void UpdateLoadingPill(ShellViewModel shell) =>
        LoadingPill.Margin = new Thickness(0, shell.IsCollectPage || shell.IsComikePage ? PillTopOverBar : PillTop, 0, 0);
}
