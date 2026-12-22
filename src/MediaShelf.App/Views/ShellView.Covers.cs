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

    /// <summary>ブラウザの下に空けている高さと、そのときの裏の作業の列の開き方。</summary>
    private (double Room, bool JobsOpen) _bottomRoom;

    /// <summary>
    /// 下の端に重ねる部品の分だけブラウザを短くする。部品が出ている間は、空ける高さを縮めない（2026-12-22 ユーザー指摘「Civitai が裏の作業の
    /// モーダルの高さに応じて要素の高さが変わってしまう」: 作業が進んで行が増減するたびにブラウザの高さが変わり、画面の高さで作るサイトが伸び縮みしていた）。
    /// 縮めるのは、部品が消えたときと、裏の作業の列を開く・閉じるとき（自分で替えたとき）だけ。
    /// </summary>
    private void UpdateBottomRoom()
    {
        var top = Math.Max(Top(Activity.Card), Top(ExternalDropPill));
        var room = top > 0 ? Math.Max(0, top + 8 - MainContent.Margin.Bottom - Status.ActualHeight) : 0;
        var jobsOpen = DataContext is ShellViewModel { Jobs.IsOpen: true };
        room = BrowserFrame.HeldRoom(room, jobsOpen, _bottomRoom);
        _bottomRoom = (room, jobsOpen);
        BrowserFrame.SetBottomRoom(CollectHost, room);
        BrowserFrame.SetBottomRoom(ComikeHost, room);

        // 下の端から、部品の上の端まで
        static double Top(FrameworkElement part) => part.IsVisible ? part.ActualHeight + part.Margin.Bottom : 0;
    }

    private void UpdateLoadingPill(ShellViewModel shell) =>
        LoadingPill.Margin = new Thickness(0, shell.IsCollectPage || shell.IsComikePage ? PillTopOverBar : PillTop, 0, 0);
}
