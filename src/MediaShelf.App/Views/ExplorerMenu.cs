using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using MediaShelf.App.Services;
using MediaShelf.Platform;

namespace MediaShelf.App.Views;

/// <summary>
/// ファイル・フォルダーの右クリックのメニューの下に、エクスプローラーの右クリックと同じ項目（プログラムから開く・送る・圧縮・ほかのアプリが足したものなど）を足す（2026-12-17）。
/// 開く・切り取り・コピー・削除・名前の変更・プロパティは、ライブラリの記録も一緒に直すアプリの項目があるので、重ねて出さない。
/// 読むのに少しかかるので、アプリの項目を先に出し、読めたら下に足す。
/// </summary>
internal static class ExplorerMenu
{
    /// <summary>アプリの項目と重なるので出さない操作。</summary>
    private static readonly HashSet<string> Own = new(StringComparer.OrdinalIgnoreCase)
    {
        "open", "cut", "copy", "paste", "delete", "rename", "properties", "copyaspath", "explore", "opennewwindow",
    };

    /// <summary>足した項目の印（開き直したときに外す）。</summary>
    private static readonly object Mark = new();

    /// <summary>今このメニューに出している分（開き直したら、前の分の返事は捨てる）。</summary>
    private static readonly DependencyProperty SessionProperty = DependencyProperty.RegisterAttached("Session", typeof(Session), typeof(ExplorerMenu));

    /// <summary>
    /// 読むか。ほかのアプリの部品をこのプロセスに読み込むので、ふつうに起動したアプリだけで使う（テスト・画面の書き出しでは、頼んだときだけ）。
    /// </summary>
    public static bool IsOn { get; set; }

    /// <summary>前に足した項目の高さ。読んでいる間もこの高さをとり、読めたときにメニューが動いて別の項目を押さないようにする。</summary>
    private static double _lastHeight;

    /// <summary>メニューを開いた: paths の項目を読み始める。終わったら、足し終えている（テスト・見本の画面は待つ）。</summary>
    /// <param name="nested">もともと長いメニュー: 「エクスプローラーの項目」の中に入れる。</param>
    /// <param name="failed">実行できなかったとき（項目の名前）。</param>
    public static async Task AttachAsync(ContextMenu menu, IReadOnlyList<string> paths, bool nested, Action<string>? failed = null)
    {
        Detach(menu);
        if (paths.Count == 0)
            return;
        var session = new Session(new ShellMenuThread.Place(), paths, menu, failed);
        menu.SetValue(SessionProperty, session);
        var waiting = new MenuItem { Header = "エクスプローラーの項目を読んでいます…", IsEnabled = false, Tag = Mark, VerticalContentAlignment = VerticalAlignment.Top };
        var inside = new MenuItem { Header = "エクスプローラーの項目", Tag = Mark };
        menu.Items.Add(new Separator { Tag = Mark });
        if (nested)
        {
            waiting.Tag = null;
            inside.Items.Add(waiting);
            menu.Items.Add(inside);
        }
        else
        {
            waiting.MinHeight = _lastHeight;
            menu.Items.Add(waiting);
        }
        menu.Closed += session.OnClosed;
        var entries = await session.OpenAsync(Keyboard.Modifiers.HasFlag(ModifierKeys.Shift));
        if (!ReferenceEquals(menu.GetValue(SessionProperty), session))
            return; // もう開き直した
        var items = session.Build(entries, outer: true, hasOpenWith: !nested);
        if (nested && items.Count > 0)
        {
            inside.Items.Clear();
            foreach (var item in items)
                inside.Items.Add(item);
            return;
        }
        RemoveMarked(menu);
        if (items.Count == 0)
            return;
        menu.Items.Add(new Separator { Tag = Mark });
        foreach (var item in items)
        {
            item.Tag = Mark;
            menu.Items.Add(item);
        }
        _ = menu.Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Background, () =>
        {
            if (items.Sum(i => i.ActualHeight) is > 0 and var height)
                _lastHeight = height;
        });
    }

    private static void Detach(ContextMenu menu)
    {
        if (menu.GetValue(SessionProperty) is Session old)
        {
            menu.Closed -= old.OnClosed;
            old.Release();
            menu.ClearValue(SessionProperty);
        }
        RemoveMarked(menu);
    }

    private static void RemoveMarked(ContextMenu menu)
    {
        foreach (var item in menu.Items.OfType<FrameworkElement>().Where(i => ReferenceEquals(i.Tag, Mark)).ToList())
            menu.Items.Remove(item);
    }

    /// <summary>出す項目だけにして、区切りが続いたり端に来たりしないようにする。</summary>
    /// <param name="hasOpenWith">アプリのメニューに「プログラムから開く…」がある（ファイルの短いメニュー）。</param>
    internal static List<ShellMenuEntry> Tidy(IEnumerable<ShellMenuEntry> entries, bool outer, bool hasOpenWith = false)
    {
        var kept = new List<ShellMenuEntry>();
        foreach (var entry in entries)
        {
            if (entry.IsSeparator ? kept.Count == 0 || kept[^1].IsSeparator : outer && (Own.Contains(entry.Verb) || hasOpenWith && entry.Verb.Equals("openas", StringComparison.OrdinalIgnoreCase) || entry is { IsDefault: true, Submenu: 0 }))
                continue;
            kept.Add(entry);
        }
        if (kept.Count > 0 && kept[^1].IsSeparator)
            kept.RemoveAt(kept.Count - 1);
        return kept;
    }

    /// <summary>Windows のメニューの文（「送る(&amp;N)」）を、WPF の書き方にする。</summary>
    internal static (string Header, string Gesture) Label(string text)
    {
        var parts = text.Split('\t', 2);
        var header = parts[0].Replace("_", "__").Replace("&&", "\0").Replace("&", "_").Replace("\0", "&");
        return (header, parts.Length > 1 ? parts[1] : "");
    }

    /// <summary>1 回開いた分。</summary>
    internal sealed class Session(ShellMenuThread.Place place, IReadOnlyList<string> paths, ContextMenu menu, Action<string>? failed)
    {
        private ShellContextMenu? _shell;
        private bool _isReleased, _isChosen;

        public Task<IReadOnlyList<ShellMenuEntry>> OpenAsync(bool extended) => place.Run(() =>
        {
            if (_isReleased)
                return (IReadOnlyList<ShellMenuEntry>)[];
            _shell = ShellContextMenu.Create(paths, extended);
            return _shell?.Read() ?? [];
        });

        public List<Control> Build(IEnumerable<ShellMenuEntry> entries, bool outer, bool hasOpenWith = false)
        {
            var items = new List<Control>();
            foreach (var entry in Tidy(entries, outer, hasOpenWith))
                items.Add(entry.IsSeparator ? new Separator() : Make(entry));
            return items;
        }

        /// <summary>
        /// 中の項目を読む。「送る」などは Windows が裏で集めていて、初めは空か、1 つずつ増えるので、増えなくなるまで少し待つ。
        /// </summary>
        internal async Task<IReadOnlyList<ShellMenuEntry>> ReadInsideAsync(nint submenu)
        {
            IReadOnlyList<ShellMenuEntry> read = [];
            for (int tries = 0, same = 0; tries < 30; tries++)
            {
                var now = await place.Run(() => _isReleased ? [] : _shell?.Read(submenu) ?? []);
                same = now.Count == read.Count ? same + 1 : 0;
                read = now;
                // 少ししか入っていないときは、まだ集めている途中かもしれないので長めに待つ（PC が混んでいると「送る」が 2 つだけになった）
                if (_isReleased || read.Count > 0 && same >= (read.Count > 3 ? 2 : 5) || tries == 0 && read.Count > 3)
                    break;
                await Task.Delay(60);
            }
            return read;
        }

        private MenuItem Make(ShellMenuEntry entry)
        {
            var (header, gesture) = Label(entry.Text);
            var item = new MenuItem { Header = header, InputGestureText = gesture, IsEnabled = entry.IsEnabled, IsChecked = entry.IsChecked };
            if (entry.Icon is { } icon)
            {
                var picture = BitmapSource.Create(icon.Width, icon.Height, 96, 96, PixelFormats.Pbgra32, null, icon.Pixels, icon.Width * 4);
                picture.Freeze();
                var image = new Image { Source = picture, Width = 16, Height = 16, HorizontalAlignment = HorizontalAlignment.Left };
                RenderOptions.SetBitmapScalingMode(image, BitmapScalingMode.HighQuality);
                item.Icon = image;
            }
            if (entry.Submenu == 0)
            {
                item.Click += (_, e) =>
                {
                    e.Handled = true;
                    Choose(entry);
                };
                return item;
            }
            // 中の項目は、開いたときに読む（「送る」「プログラムから開く」は、そのときに作られる）
            item.Items.Add(new MenuItem { Header = "読み込んでいます…", IsEnabled = false });
            var isRead = false;
            item.SubmenuOpened += async (_, e) =>
            {
                if (!ReferenceEquals(e.OriginalSource, item) || isRead)
                    return;
                isRead = true;
                var inside = await ReadInsideAsync(entry.Submenu);
                item.Items.Clear();
                foreach (var child in Build(inside, outer: false))
                    item.Items.Add(child);
                if (item.Items.Count == 0)
                    item.Items.Add(new MenuItem { Header = "（項目がありません）", IsEnabled = false });
            };
            return item;
        }

        private async void Choose(ShellMenuEntry entry)
        {
            _isChosen = true;
            var target = (menu.PlacementTarget is { } element ? Window.GetWindow(element) : null) ?? Application.Current?.MainWindow;
            var owner = target is null ? 0 : new WindowInteropHelper(target).Handle;
            var done = await place.Run(() =>
            {
                var started = _shell?.Invoke(entry.Id, owner, Path.GetDirectoryName(paths[0])) == true;
                Close();
                return started;
            });
            if (!done)
                failed?.Invoke(Label(entry.Text).Header.Replace("_", ""));
        }

        /// <summary>閉じた。選んだ項目の実行は、閉じたあとに来ることがあるので、少し待ってから手放す。</summary>
        public void OnClosed(object sender, RoutedEventArgs e)
        {
            if (!ReferenceEquals(e.OriginalSource, menu))
                return;
            menu.Closed -= OnClosed;
            menu.Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Background, () =>
            {
                if (!_isChosen)
                    Release();
            });
        }

        public void Release()
        {
            if (!_isChosen)
                _ = place.Run(() => { Close(); return 0; });
        }

        private void Close()
        {
            _isReleased = true;
            _shell?.Dispose();
            _shell = null;
        }
    }
}
