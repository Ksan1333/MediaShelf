using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using MediaShelf.Platform;

namespace MediaShelf.App.Views;

/// <summary>ゲームの後ろに敷く黒い幕（2026-12-18 ユーザー指摘「パソコン全体の画面がでてしまう」）。Moonlight にゲームの周りのデスクトップを映さない。</summary>
internal interface IGameCover : IDisposable
{
    /// <summary>主の画面いっぱいにして、ゲームの窓のすぐ後ろに置き直す。</summary>
    void Behind(nint game);
}

/// <summary>押しても下に通し、タスクバーにも Alt+Tab にも出ない、黒いだけの窓（画面のスレッドで作る）。</summary>
internal sealed class GameCover : IGameCover
{
    private readonly Window _window;
    private readonly nint _hwnd;

    private GameCover()
    {
        _window = new Window
        {
            Title = "MediaShelf",
            WindowStyle = WindowStyle.None,
            ResizeMode = ResizeMode.NoResize,
            AllowsTransparency = true,
            Background = Brushes.Black,
            ShowInTaskbar = false,
            ShowActivated = false,
            Focusable = false,
            Left = -32000,
            Top = -32000,
            Width = 1,
            Height = 1,
        };
        _hwnd = new WindowInteropHelper(_window).EnsureHandle();
        GameWindows.MakeCover(_hwnd);
        _window.Show();
    }

    public static IGameCover Show(nint game)
    {
        var cover = new GameCover();
        cover.Behind(game);
        return cover;
    }

    public void Behind(nint game) => GameWindows.CoverBehind(_hwnd, game);

    public void Dispose() => _window.Close();
}
