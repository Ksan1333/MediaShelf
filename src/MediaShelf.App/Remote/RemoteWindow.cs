using System.Globalization;
using System.IO;
using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using MediaShelf.Remote;

namespace MediaShelf.App.Remote;

/// <summary>
/// 「スマホから見る」の窓（サーバーのプロセスの中。トレイのアイコン・MediaShelf の設定から開く）。
/// 端末をつなぐ（ペアリングのコード）・つないだ端末・公開フォルダー・棚（漫画）の見せ方・外からつなぐアドレス（Tailscale）・起動の設定・転送の記録。
/// 操作はどれも管理 API（/api/admin/*）を持ち主の鍵で呼ぶ（スマホからの操作と同じ確かめ方を通すため）。
/// サーバーの窓は MediaShelf 本体のテーマ（App.xaml）を持たないので、見た目はここで決める（明るい地・説明は 13px 以上）。
/// </summary>
internal sealed class RemoteWindow : Window
{
    private static readonly Brush Paper = Hex("#F5F6F8");
    private static readonly Brush CardBrush = Brushes.White;
    private static readonly Brush Ink = Hex("#15181F");
    private static readonly Brush Sub = Hex("#4A5060");
    private static readonly Brush Line = Hex("#DDE0E6");
    private static readonly Brush Accent = Hex("#6A2FD0");
    private static readonly Brush Danger = Hex("#B3261E");
    private static readonly Brush Good = Hex("#127A4A");

    private readonly ServerHost _host;
    private readonly DispatcherTimerHolder _timer;
    private RemoteAdminClient? _client;
    private JsonObject? _state;
    private bool _settingsFilled;

    private readonly TextBlock _status = Text("", 14, Sub);
    private readonly Button _pauseButton = MakeButton("一時停止する");
    private readonly StackPanel _pcPanel = new();
    private readonly StackPanel _pairPanel = new();
    private readonly StackPanel _devicesPanel = new();
    private readonly StackPanel _rootsPanel = new();
    private readonly StackPanel _shelfPanel = new();
    private readonly StackPanel _historyPanel = new();
    private readonly TextBox _serverName = Input();
    private readonly TextBox _port = Input(120);
    private readonly TextBox _ffmpeg = Input();
    private readonly CheckBox _autostart = Check("Windows の起動時にサーバーを起動する（タスクトレイにいます）");
    private readonly CheckBox _hideR18 = Check("R18 の作品をスマホの棚に出さない");
    private readonly Button _restart = MakeButton("サーバーを再起動");
    private bool _updatingChecks;

    public RemoteWindow(ServerHost host)
    {
        _host = host;
        Title = "スマホから見る - MediaShelf";
        Width = 720;
        Height = 820;
        MinWidth = 560;
        MinHeight = 480;
        Background = Paper;
        FontFamily = new FontFamily("Yu Gothic UI, Meiryo UI, Segoe UI");
        FontSize = 14;
        Foreground = Ink;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        try { Icon = System.Windows.Media.Imaging.BitmapFrame.Create(new Uri("pack://application:,,,/MediaShelf;component/Assets/MediaShelf.ico")); }
        catch (Exception e) when (e is IOException or UriFormatException or NotSupportedException) { }

        var column = new StackPanel { Margin = new Thickness(24, 20, 24, 28), MaxWidth = 760 };
        column.Children.Add(Text("スマホから見る", 22, Ink, FontWeights.SemiBold));
        column.Children.Add(Wrap("スマホ（MediaShelf Pocket・iPhone のブラウザーの MediaShelf Go）から、この PC の漫画とフォルダーを見られます。家の Wi-Fi と、Tailscale でつないだ外出先から使えます。", Sub));
        var head = new DockPanel { Margin = new Thickness(0, 12, 0, 0) };
        DockPanel.SetDock(_pauseButton, Dock.Right);
        head.Children.Add(_pauseButton);
        head.Children.Add(_status);
        _status.VerticalAlignment = VerticalAlignment.Center;
        _status.TextWrapping = TextWrapping.Wrap;
        column.Children.Add(head);
        _pauseButton.Click += async (_, _) => await RunAsync(async c =>
        {
            var paused = _state?["paused"]?.GetValue<bool>() ?? false;
            await c.PauseAsync(!paused);
            _host.UpdateTip();
        });
        _restart.Click += async (_, _) => await RestartAsync();
        _restart.Visibility = Visibility.Collapsed;
        _restart.HorizontalAlignment = HorizontalAlignment.Left;
        _restart.Margin = new Thickness(0, 8, 0, 0);
        column.Children.Add(_restart);

        column.Children.Add(Card("端末をつなぐ", _pairPanel,
            "スマホのアプリ（または Go のページ）で「PC とつなぐ」を選び、ここに出る 6 桁のコードを入れます。つなぐときは、スマホと PC が同じ家の Wi-Fi にいる必要があります。"));
        column.Children.Add(Card("つないだ端末", _devicesPanel, null));
        column.Children.Add(Card("公開フォルダー", _rootsPanel,
            "転送のタブで見せるフォルダーです。「スマホから書き込める」にしたフォルダーには、スマホから写真を送れます。"));
        column.Children.Add(Card("棚（漫画）", _shelfPanel, "MediaShelf のライブラリの漫画を、シリーズにまとめてスマホに見せます。"));
        column.Children.Add(Card("外からつなぐ", _pcPanel, null));
        column.Children.Add(Card("設定", BuildSettings(), null));
        column.Children.Add(Card("転送の記録", _historyPanel, null));

        Content = new ScrollViewer { Content = column, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };

        _timer = new DispatcherTimerHolder(TimeSpan.FromSeconds(3), RefreshAsync);
        Loaded += async (_, _) => { Reconnect(); await RefreshAsync(); };
        Closed += (_, _) => { _timer.Dispose(); _client?.Dispose(); };
    }

    /// <summary>サーバーを起こし直したあと（ポートが変わることがある）。</summary>
    public void Reconnect()
    {
        _client?.Dispose();
        _client = _host.CreateClient();
        _settingsFilled = false;
        RefreshSoon();
    }

    public void RefreshSoon() => _ = Dispatcher.InvokeAsync(async () => await RefreshAsync());

    private async Task RestartAsync()
    {
        _restart.IsEnabled = false;
        try { await _host.RestartAsync(); }
        finally { _restart.IsEnabled = true; }
    }

    // ---- 読み直して描く ----

    private async Task RefreshAsync()
    {
        if (!IsVisible)
            return;
        if (_client is null)
        {
            _state = null;
            RenderStopped();
            return;
        }
        try
        {
            _state = await _client.StateAsync();
        }
        catch (RemoteAdminException e)
        {
            _status.Text = e.Message;
            _status.Foreground = Danger;
            return;
        }
        Render(_state);
        await RefreshHistoryAsync();
    }

    private void RenderStopped()
    {
        _status.Text = _host.StartError ?? "サーバーが止まっています";
        _status.Foreground = Danger;
        _pauseButton.IsEnabled = false;
        _restart.Visibility = Visibility.Visible;
    }

    private void Render(JsonObject s)
    {
        var paused = Bool(s, "paused");
        var port = s["port"]?.GetValue<int>() ?? 0;
        _status.Text = paused
            ? "一時停止中：スマホからは見られません"
            : $"動いています（ポート {port}・版 {Str(s, "version")}）";
        _status.Foreground = paused ? Danger : Good;
        _pauseButton.IsEnabled = true;
        _pauseButton.Content = paused ? "一時停止をやめる" : "一時停止する";
        _restart.Visibility = _host.RestartNeeded ? Visibility.Visible : Visibility.Collapsed;

        RenderPair(s);
        RenderDevices(s);
        RenderRoots(s);
        RenderShelf(s);
        RenderPc(s, port);
        if (!_settingsFilled)
        {
            _serverName.Text = Str(s, "serverName");
            _port.Text = port.ToString(CultureInfo.InvariantCulture);
            _ffmpeg.Text = s["ffmpeg"]?["configured"]?.GetValue<string>() ?? "";
            _settingsFilled = true;
        }
        _updatingChecks = true;
        _autostart.IsChecked = s["autostart"]?.GetValue<bool>() == true;
        _hideR18.IsChecked = Bool(s, "shelfHideR18");
        _updatingChecks = false;
    }

    private void RenderPair(JsonObject s)
    {
        _pairPanel.Children.Clear();
        if (s["pair"] is JsonObject pair)
        {
            var code = Str(pair, "code");
            var expires = DateTimeOffset.FromUnixTimeMilliseconds(pair["expiresAt"]?.GetValue<long>() ?? 0).ToLocalTime();
            _pairPanel.Children.Add(Text(code.Length == 6 ? $"{code[..3]} {code[3..]}" : code, 40, Accent, FontWeights.Bold));
            _pairPanel.Children.Add(Wrap($"{expires:HH:mm} まで使えます。つなぎ終わると消えます。", Sub));
            var cancel = MakeButton("やめる");
            cancel.HorizontalAlignment = HorizontalAlignment.Left;
            cancel.Margin = new Thickness(0, 6, 0, 0); // 本文と左をそろえる（MakeButton の既定は横に並べるための左の 6）
            cancel.Click += async (_, _) => await RunAsync(c => c.CancelPairCodeAsync());
            _pairPanel.Children.Add(cancel);
        }
        else
        {
            var start = MakeButton("コードを出す", primary: true);
            start.HorizontalAlignment = HorizontalAlignment.Left;
            start.Margin = new Thickness(0, 6, 0, 0);
            start.Click += async (_, _) => await RunAsync(c => c.NewPairCodeAsync());
            _pairPanel.Children.Add(start);
        }
    }

    private void RenderDevices(JsonObject s)
    {
        _devicesPanel.Children.Clear();
        var devices = s["devices"] as JsonArray ?? new JsonArray();
        if (devices.Count == 0)
        {
            _devicesPanel.Children.Add(Wrap("まだありません。", Sub));
            return;
        }
        foreach (var d in devices.OfType<JsonObject>())
        {
            var id = d["id"]!.GetValue<long>();
            var name = Str(d, "name");
            var revoked = Bool(d, "revoked");
            var last = d["lastSeen"] is JsonValue v && v.TryGetValue<long>(out var ms) && ms > 0
                ? DateTimeOffset.FromUnixTimeMilliseconds(ms).ToLocalTime().ToString("M/d HH:mm", CultureInfo.InvariantCulture)
                : "まだ";
            var row = Row();
            var info = new StackPanel();
            info.Children.Add(Text(name, 15, revoked ? Sub : Ink, FontWeights.SemiBold));
            info.Children.Add(Text(revoked ? "使えなくしています" : $"最後につないだ日時：{last}", 13, revoked ? Danger : Sub));
            var toggle = MakeButton(revoked ? "使えるようにする" : "使えなくする");
            toggle.Click += async (_, _) => await RunAsync(c => c.SetDeviceRevokedAsync(id, !revoked));
            var remove = MakeButton("削除");
            remove.Foreground = Danger;
            remove.Click += async (_, _) =>
            {
                if (MessageBox.Show(this, $"「{name}」を削除しますか？\n\nもう一度使うには、つなぎ直す（コードを入れる）必要があります。", "スマホから見る",
                    MessageBoxButton.OKCancel, MessageBoxImage.Question) == MessageBoxResult.OK)
                    await RunAsync(c => c.RemoveDeviceAsync(id));
            };
            AddRow(row, info, toggle, remove);
            _devicesPanel.Children.Add(row);
        }
    }

    private void RenderRoots(JsonObject s)
    {
        _rootsPanel.Children.Clear();
        foreach (var r in (s["roots"] as JsonArray ?? new JsonArray()).OfType<JsonObject>())
        {
            var id = r["id"]!.GetValue<long>();
            var name = Str(r, "name");
            var writable = Bool(r, "writable");
            var row = Row();
            var info = new StackPanel();
            info.Children.Add(Text(name, 15, Ink, FontWeights.SemiBold));
            var path = Text(Str(r, "path"), 13, Sub);
            path.TextTrimming = TextTrimming.CharacterEllipsis;
            path.ToolTip = Str(r, "path");
            info.Children.Add(path);
            var write = Check("スマホから書き込める");
            write.IsChecked = writable;
            write.Margin = new Thickness(0, 4, 0, 0);
            write.Click += async (_, _) => await RunAsync(c => c.UpdateRootAsync(id, null, write.IsChecked == true));
            info.Children.Add(write);
            var rename = MakeButton("名前を変える");
            rename.Click += async (_, _) =>
            {
                if (AskText("スマホに見せる名前", name) is { } newName && newName != name)
                    await RunAsync(c => c.UpdateRootAsync(id, newName, null));
            };
            var remove = MakeButton("外す");
            remove.Foreground = Danger;
            remove.Click += async (_, _) =>
            {
                if (MessageBox.Show(this, $"「{name}」を公開フォルダーから外しますか？\n\nフォルダーの中身は消えません。", "スマホから見る",
                    MessageBoxButton.OKCancel, MessageBoxImage.Question) == MessageBoxResult.OK)
                    await RunAsync(c => c.RemoveRootAsync(id));
            };
            AddRow(row, info, rename, remove);
            _rootsPanel.Children.Add(row);
        }
        var add = MakeButton("フォルダーを足す…", primary: true);
        add.HorizontalAlignment = HorizontalAlignment.Left;
        add.Margin = new Thickness(0, 10, 0, 0);
        add.Click += async (_, _) =>
        {
            var dialog = new Microsoft.Win32.OpenFolderDialog { Title = "スマホに見せるフォルダーを選ぶ" };
            if (dialog.ShowDialog(this) == true)
                await RunAsync(c => c.AddRootAsync(dialog.FolderName, null, writable: false));
        };
        _rootsPanel.Children.Add(add);
    }

    private void RenderShelf(JsonObject s)
    {
        _shelfPanel.Children.Clear();
        if (Bool(s, "shelf"))
            _shelfPanel.Children.Add(Text("使えます", 14, Good, FontWeights.SemiBold));
        else
            _shelfPanel.Children.Add(Wrap(_host.ShelfProblem ?? "MediaShelf のライブラリを開けません", Danger));
        _shelfPanel.Children.Add(_hideR18);
    }

    private void RenderPc(JsonObject s, int port)
    {
        _pcPanel.Children.Clear();
        var lan = NetworkHost.LanAddresses(NetworkHost.ReadAdapters());
        _pcPanel.Children.Add(Text("家の Wi-Fi から", 13, Sub));
        _pcPanel.Children.Add(Selectable(lan.Count == 0 ? "（家の LAN のアドレスが見つかりません）" : string.Join("\n", lan.Select(ip => $"http://{ip}:{port}/"))));
        _pcPanel.Children.Add(Text("外出先から（Tailscale）", 13, Sub, margin: new Thickness(0, 10, 0, 0)));
        if (s["tailscale"] is JsonObject ts)
        {
            _pcPanel.Children.Add(Selectable(Str(ts, "address")));
            _pcPanel.Children.Add(Wrap($"iPhone のブラウザーで使うときは、PC で「tailscale serve --bg {port}」を一度実行し、出てきた https://… のアドレスを開きます。", Sub));
        }
        else
        {
            _pcPanel.Children.Add(Wrap("Tailscale が動いていません。外出先から見るには、PC とスマホに Tailscale を入れて、同じアカウントでログインします。", Sub));
        }
        var ff = s["ffmpeg"] as JsonObject;
        var found = ff?["found"]?.GetValue<bool>() == true;
        _pcPanel.Children.Add(Text(found ? $"ffmpeg：見つかりました（{ff?["version"]?.GetValue<string>() ?? "版は不明"}）" : "ffmpeg：見つかりません（HEIC の写真・動画のサムネイルと低画質版が作れません）",
            13, found ? Sub : Danger, margin: new Thickness(0, 10, 0, 0)));
    }

    private async Task RefreshHistoryAsync()
    {
        if (_client is null)
            return;
        JsonObject h;
        try { h = await _client.HistoryAsync(20); }
        catch (RemoteAdminException) { return; }
        _historyPanel.Children.Clear();
        var items = (h["items"] as JsonArray ?? new JsonArray()).OfType<JsonObject>().ToList();
        if (items.Count == 0)
        {
            _historyPanel.Children.Add(Wrap("まだありません。", Sub));
            return;
        }
        foreach (var i in items)
        {
            var at = i["at"] is JsonValue v && v.TryGetValue<long>(out var ms) ? DateTimeOffset.FromUnixTimeMilliseconds(ms).ToLocalTime().ToString("M/d HH:mm", CultureInfo.InvariantCulture) : "";
            var dir = Str(i, "direction") == "up" ? "受け取り" : "送り";
            var ok = Str(i, "status") is "sent" or "saved" or "skipped";
            _historyPanel.Children.Add(Text($"{at}  {Str(i, "deviceName")}  {dir}  {Str(i, "name")}{(ok ? "" : $"（{Str(i, "status")}）")}", 13, ok ? Ink : Danger));
        }
    }

    private FrameworkElement BuildSettings()
    {
        var panel = new StackPanel();
        _autostart.Click += async (_, _) =>
        {
            if (!_updatingChecks)
                await RunAsync(c => c.AutostartAsync(_autostart.IsChecked == true));
        };
        _hideR18.Click += async (_, _) =>
        {
            if (!_updatingChecks)
                await RunAsync(c => c.SettingsAsync(new JsonObject { ["shelfHideR18"] = _hideR18.IsChecked == true }));
        };
        _hideR18.Margin = new Thickness(0, 8, 0, 0);
        panel.Children.Add(_autostart);
        panel.Children.Add(Labeled("スマホに見せる PC の名前", _serverName));
        panel.Children.Add(Labeled("ポート（変えたら再起動）", _port));
        panel.Children.Add(Labeled("ffmpeg の場所（空なら PATH から探す）", _ffmpeg));
        var save = MakeButton("保存", primary: true);
        save.HorizontalAlignment = HorizontalAlignment.Left;
        save.Margin = new Thickness(0, 12, 0, 0);
        save.Click += async (_, _) =>
        {
            var changes = new JsonObject { ["serverName"] = _serverName.Text, ["ffmpegPath"] = _ffmpeg.Text };
            var oldPort = _state?["port"]?.GetValue<int>();
            if (int.TryParse(_port.Text.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var p) && p != oldPort)
                changes["port"] = p;
            else if (!int.TryParse(_port.Text.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out _))
            {
                MessageBox.Show(this, "ポートは数字で入れてください（1024〜65535）", "スマホから見る", MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }
            await RunAsync(async c =>
            {
                var r = await c.SettingsAsync(changes);
                if (r["restartNeeded"]?.GetValue<bool>() == true)
                    _host.RestartNeeded = true;
                _settingsFilled = false;
            });
        };
        panel.Children.Add(save);
        return panel;
    }

    /// <summary>管理 API を呼び、断られたら理由を出す。終わったら読み直す。</summary>
    private async Task RunAsync(Func<RemoteAdminClient, Task> action)
    {
        if (_client is null)
            return;
        try
        {
            await action(_client);
        }
        catch (RemoteAdminException e)
        {
            MessageBox.Show(this, e.Message, "スマホから見る", MessageBoxButton.OK, MessageBoxImage.Information);
        }
        await RefreshAsync();
    }

    private string? AskText(string label, string value)
    {
        var box = Input();
        box.Text = value;
        var ok = MakeButton("OK", primary: true);
        var cancel = MakeButton("やめる");
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 14, 0, 0) };
        buttons.Children.Add(ok);
        buttons.Children.Add(cancel);
        var body = new StackPanel { Margin = new Thickness(20) };
        body.Children.Add(Text(label, 14, Ink));
        body.Children.Add(box);
        body.Children.Add(buttons);
        var dialog = new Window
        {
            Owner = this, Title = "スマホから見る", Content = body, SizeToContent = SizeToContent.WidthAndHeight, MinWidth = 380,
            ResizeMode = ResizeMode.NoResize, WindowStartupLocation = WindowStartupLocation.CenterOwner, Background = Paper,
            FontFamily = this.FontFamily, FontSize = this.FontSize,
        };
        ok.IsDefault = true;
        cancel.IsCancel = true;
        ok.Click += (_, _) => dialog.DialogResult = true;
        dialog.Loaded += (_, _) => { box.Focus(); box.SelectAll(); };
        return dialog.ShowDialog() == true ? box.Text.Trim() : null;
    }

    // ---- 部品 ----

    private static Brush Hex(string hex)
    {
        var b = new SolidColorBrush((Color)ColorConverter.ConvertFromString(hex)!);
        b.Freeze();
        return b;
    }

    private static string Str(JsonObject o, string key) => o[key] is JsonValue v && v.TryGetValue<string>(out var s) ? s : "";

    private static bool Bool(JsonObject o, string key) => o[key] is JsonValue v && v.TryGetValue<bool>(out var b) && b;

    private static TextBlock Text(string text, double size, Brush color, FontWeight? weight = null, Thickness? margin = null) => new()
    {
        Text = text, FontSize = size, Foreground = color, FontWeight = weight ?? FontWeights.Normal, Margin = margin ?? new Thickness(0, 2, 0, 2),
    };

    private static TextBlock Wrap(string text, Brush color) => new()
    {
        Text = text, FontSize = 13, Foreground = color, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 4, 0, 4), LineHeight = 20,
    };

    private static TextBox Selectable(string text) => new()
    {
        Text = text, IsReadOnly = true, BorderThickness = new Thickness(0), Background = Brushes.Transparent, FontSize = 14,
        Foreground = Ink, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 2, 0, 2),
    };

    private static TextBox Input(double width = double.NaN) => new()
    {
        Width = width, FontSize = 14, Padding = new Thickness(6, 4, 6, 4), BorderBrush = Line, Margin = new Thickness(0, 4, 0, 0),
        HorizontalAlignment = double.IsNaN(width) ? HorizontalAlignment.Stretch : HorizontalAlignment.Left,
    };

    private static CheckBox Check(string text) => new()
    {
        Content = new TextBlock { Text = text, FontSize = 14, TextWrapping = TextWrapping.Wrap }, Foreground = Ink, VerticalContentAlignment = VerticalAlignment.Center,
    };

    private static Button MakeButton(string text, bool primary = false) => new()
    {
        Content = text, FontSize = 14, Padding = new Thickness(14, 6, 14, 6), Margin = new Thickness(6, 0, 0, 0), MinWidth = 72,
        Background = primary ? Accent : Brushes.White, Foreground = primary ? Brushes.White : Ink, BorderBrush = primary ? Accent : Line,
        Cursor = System.Windows.Input.Cursors.Hand, Template = ButtonTemplate,
    };

    /// <summary>
    /// ボタンの形。Windows の既定の形はマウスを乗せると地を水色（#BEE6FD）に変えるので、紫のボタンの白い文字が読めなくなる。
    /// 地の色は変えずに、枠を紫にする・少し薄くするだけにする。
    /// </summary>
    private static readonly ControlTemplate ButtonTemplate = MakeButtonTemplate();

    private static ControlTemplate MakeButtonTemplate()
    {
        var border = new FrameworkElementFactory(typeof(Border), "Bd");
        border.SetValue(Border.BackgroundProperty, new TemplateBindingExtension(Control.BackgroundProperty));
        border.SetValue(Border.BorderBrushProperty, new TemplateBindingExtension(Control.BorderBrushProperty));
        border.SetValue(Border.BorderThicknessProperty, new Thickness(1));
        border.SetValue(Border.CornerRadiusProperty, new CornerRadius(6));
        border.SetValue(Border.PaddingProperty, new TemplateBindingExtension(Control.PaddingProperty));
        border.SetValue(UIElement.SnapsToDevicePixelsProperty, true);
        var content = new FrameworkElementFactory(typeof(ContentPresenter));
        content.SetValue(FrameworkElement.HorizontalAlignmentProperty, HorizontalAlignment.Center);
        content.SetValue(FrameworkElement.VerticalAlignmentProperty, VerticalAlignment.Center);
        border.AppendChild(content);
        var template = new ControlTemplate(typeof(Button)) { VisualTree = border };
        var hover = new Trigger { Property = UIElement.IsMouseOverProperty, Value = true };
        hover.Setters.Add(new Setter(Border.BorderBrushProperty, Accent, "Bd"));
        template.Triggers.Add(hover);
        var pressed = new Trigger { Property = System.Windows.Controls.Primitives.ButtonBase.IsPressedProperty, Value = true };
        pressed.Setters.Add(new Setter(UIElement.OpacityProperty, 0.85, "Bd"));
        template.Triggers.Add(pressed);
        var disabled = new Trigger { Property = UIElement.IsEnabledProperty, Value = false };
        disabled.Setters.Add(new Setter(UIElement.OpacityProperty, 0.6, "Bd"));
        template.Triggers.Add(disabled);
        return template;
    }

    private static FrameworkElement Labeled(string label, Control input)
    {
        var p = new StackPanel { Margin = new Thickness(0, 12, 0, 0) };
        p.Children.Add(Text(label, 13, Sub));
        p.Children.Add(input);
        return p;
    }

    private static Border Card(string title, FrameworkElement body, string? note)
    {
        var p = new StackPanel();
        p.Children.Add(Text(title, 17, Ink, FontWeights.SemiBold, new Thickness(0, 0, 0, 4)));
        if (note is not null)
            p.Children.Add(Wrap(note, Sub));
        p.Children.Add(body);
        return new Border
        {
            Child = p, Background = CardBrush, BorderBrush = Line, BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(12),
            Padding = new Thickness(18, 14, 18, 16), Margin = new Thickness(0, 16, 0, 0),
        };
    }

    private static Grid Row()
    {
        var g = new Grid { Margin = new Thickness(0, 6, 0, 6) };
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        return g;
    }

    private static void AddRow(Grid row, FrameworkElement info, Button a, Button b)
    {
        Grid.SetColumn(info, 0);
        Grid.SetColumn(a, 1);
        Grid.SetColumn(b, 2);
        a.VerticalAlignment = VerticalAlignment.Center;
        b.VerticalAlignment = VerticalAlignment.Center;
        row.Children.Add(info);
        row.Children.Add(a);
        row.Children.Add(b);
    }
}
