using System.Globalization;
using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using MediaShelf.App.Views;
using MediaShelf.Remote;

namespace MediaShelf.App.Remote;

/// <summary>
/// MediaShelf 本体の「ツール › スマホから見る」のページ（2026-11-30 ユーザー「ツールに組み込んで、別ウインドウで開かないように」。前はサーバーの窓）。
/// サーバー（<c>MediaShelf.exe --server</c>。トレイに常駐する別のプロセス）が <see cref="ServerLink"/> に書いたポートと持ち主の鍵で、
/// 管理 API（/api/admin/*）を呼ぶ（スマホからの操作と同じ確かめ方を通すため）。サーバーが止まっていれば、ここから起動する。
/// 見えている間だけ 3 秒ごとに読み直す。色は本体のテーマ（Themes/Theme.xaml）から取る。
/// </summary>
internal sealed class RemotePage : UserControl
{
    private readonly Brush _card = B("SurfaceBrush");
    private readonly Brush _input = B("Surface2Brush");
    private readonly Brush _ink = B("TextBrush");
    private readonly Brush _sub = B("SubtleTextBrush");
    private readonly Brush _line = B("BorderBrush");
    private readonly Brush _accent = B("Accent2Brush");
    private readonly Brush _danger = B("DangerTextBrush");
    private readonly Brush _good = B("SuccessBrush");

    private readonly Func<ServerStatus?> _readStatus;
    private readonly DispatcherTimerHolder _timer;
    private RemoteAdminClient? _client;
    private (int Port, string Key)? _clientFor;
    private ServerStatus? _status;
    private JsonObject? _state;
    private bool _settingsFilled;
    private bool _restartNeeded;
    private DateTime _startRequestedAt;

    private readonly TextBlock _statusText = new();
    private readonly Button _pauseButton;
    private readonly Button _serverButton;
    private readonly StackPanel _pcPanel = new();
    private readonly StackPanel _pairPanel = new();
    private readonly StackPanel _devicesPanel = new();
    private readonly StackPanel _rootsPanel = new();
    private readonly StackPanel _shelfPanel = new();
    private readonly StackPanel _historyPanel = new();
    private readonly PageColumns _body = new() { Margin = new Thickness(0, 12, 0, 0) };
    private readonly TextBox _serverName;
    private readonly TextBox _port;
    private readonly TextBox _ffmpeg;
    private readonly CheckBox _autostart;
    private readonly CheckBox _hideR18;
    private bool _updatingChecks;
    private bool _sample;

    /// <summary>画面の書き出し（--render-snapshot --page スマホから見る）では、本物のサーバーに問い合わせず見本を描く。</summary>
    internal static bool UseSampleForSnapshot { get; set; }

    /// <param name="readStatus">サーバーの状態を読む（テストでは代わりのものを渡す。既定は <see cref="ServerLink.Read"/>）。</param>
    public RemotePage(Func<ServerStatus?>? readStatus = null)
    {
        _readStatus = readStatus ?? (() => ServerLink.Read());
        _pauseButton = MakeButton("一時停止する");
        _serverButton = MakeButton("サーバーを起動", primary: true);
        _serverName = Input();
        _port = Input(120);
        _ffmpeg = Input();
        _autostart = Check("Windows の起動時にサーバーを起動する（タスクトレイにいます）");
        _hideR18 = Check("R18 の作品をスマホの棚に出さない");

        // 2026-12-01（ユーザー「スマホから見るの画面が左に寄ってるので、全体にしてほしい」）: 幅の上限と左寄せをやめ、ページの幅いっぱいに使う
        // 2026-12-15（ユーザー「画面を最大にすると…横にびよーんと伸びる」）: 広い窓ではカードを 2〜3 列に分ける（PageColumns）。ボタンは状態の文字のすぐ右
        var column = new StackPanel { Margin = new Thickness(16, 4, 16, 24) };
        column.Children.Add(Wrap("スマホ（MediaShelf Pocket・iPhone のブラウザーの MediaShelf Go）から、この PC の漫画とフォルダーを見られます。"
            + "サーバーはタスクトレイに常駐し、MediaShelf を閉じても動きます。家の Wi-Fi と、Tailscale でつないだ外出先から使えます。", _sub));

        var head = new WrapPanel { Margin = new Thickness(0, 10, 0, 0) };
        _statusText.FontSize = 14;
        _statusText.VerticalAlignment = VerticalAlignment.Center;
        _statusText.TextWrapping = TextWrapping.Wrap;
        _statusText.Margin = new Thickness(0, 0, 10, 0);
        head.Children.Add(_statusText);
        var buttons = new StackPanel { Orientation = Orientation.Horizontal };
        buttons.Children.Add(_serverButton);
        buttons.Children.Add(_pauseButton);
        head.Children.Add(buttons);
        column.Children.Add(head);
        // 棚が使えないときだけ、ここに理由を出す（2026-12-01 ユーザー「棚のセクションはいらない」で「棚（漫画）」のカードはなくした）
        _shelfPanel.Margin = new Thickness(0, 8, 0, 0);
        column.Children.Add(_shelfPanel);
        _pauseButton.Click += async (_, _) => await RunAsync(c => c.PauseAsync(!Bool(_state, "paused")));
        _serverButton.Click += (_, _) => StartOrRestart();

        _body.Children.Add(Card("端末をつなぐ", _pairPanel,
            "スマホのアプリ（または Go のページ）で「PC とつなぐ」を選び、ここに出る 6 桁のコードを入れます。つなぐときは、スマホと PC が同じ家の Wi-Fi にいる必要があります。"));
        _body.Children.Add(Card("つないだ端末", _devicesPanel, null));
        _body.Children.Add(Card("公開フォルダー", _rootsPanel,
            "スマホから見せるフォルダーです。「スマホから書き込める」にしたフォルダーには、スマホから写真を送れます。"));
        _body.Children.Add(Card("外からつなぐ", _pcPanel, null));
        _body.Children.Add(Card("スマホでゲームを遊ぶ", _gamePanel,
            "PC で動かしたゲームの映像と音を、スマホに送って遊べます。PC に Sunshine、スマホに Moonlight（どちらも無料）を入れて使います。"));
        _body.Children.Add(Card("設定", BuildSettings(), null));
        _body.Children.Add(Card("転送の記録", _historyPanel, null));
        column.Children.Add(_body);

        Content = new ScrollViewer { Content = column, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Focusable = false };
        Foreground = _ink;

        _timer = new DispatcherTimerHolder(TimeSpan.FromSeconds(3), RefreshAsync);
        _timer.Stop();
        IsVisibleChanged += async (_, e) =>
        {
            if (e.NewValue is true)
            {
                _timer.Start();
                await RefreshAsync();
            }
            else
            {
                _timer.Stop();
            }
        };
        Unloaded += (_, _) => _timer.Stop();
    }

    /// <summary>見本（架空の端末・フォルダー。画面の書き出しとテストで使う）を描き、サーバーには問い合わせない。</summary>
    internal void ShowSample()
    {
        _sample = true;
        _timer.Stop();
        RenderGame(installed: false, installing: false, "");
        Render(System.Text.Json.Nodes.JsonNode.Parse(SampleState)!.AsObject());
        RenderHistory(System.Text.Json.Nodes.JsonNode.Parse(SampleHistory)!.AsObject());
    }

    internal const string SampleState = """
        {"serverName":"架空のPC","port":48080,"tailscale":{"ip":"100.64.0.1","address":"http://100.64.0.1:48080/"},"paused":false,
         "shelfHideR18":true,"shelf":true,"version":"2.19.0","ffmpeg":{"found":true,"path":"C:\\tools\\ffmpeg.exe","configured":"","version":"7.1"},
         "autostart":true,
         "devices":[{"id":1,"name":"架空のスマホ","createdAt":1764460800000,"lastSeen":1764504000000,"revoked":false},
                    {"id":2,"name":"架空のタブレット","createdAt":1764460800000,"lastSeen":0,"revoked":true}],
         "roots":[{"id":1,"name":"写真","path":"D:\\架空\\写真","writable":true},{"id":2,"name":"動画","path":"D:\\架空\\動画","writable":false}],
         "pair":{"code":"123456","expiresAt":1764504600000}}
        """;

    internal const string SampleHistory = """
        {"items":[{"at":1764504000000,"deviceName":"架空のスマホ","direction":"up","name":"IMG_0001.jpg","status":"saved"},
                  {"at":1764504100000,"deviceName":"架空のスマホ","direction":"down","name":"架空.mp4","status":"failed"}]}
        """;

    // ---- サーバーの起動・起こし直し ----

    private void StartOrRestart()
    {
        if (_status is null)
        {
            // 止まっている：裏で起こす（トレイに出る）。起動するまで数秒かかる
            if (!ServerControl.Start(hidden: true))
            {
                Show("サーバーを起動できませんでした。");
                return;
            }
            _startRequestedAt = DateTime.UtcNow;
        }
        else
        {
            ServerControl.RequestRestart();
            _restartNeeded = false;
            _clientFor = null;
        }
        _statusText.Text = "起動しています…";
        _statusText.Foreground = _sub;
        _serverButton.IsEnabled = false;
    }

    // ---- 読み直して描く ----

    /// <summary>サーバーの状態を読み、管理 API で今の設定を読んで描く（テストでは直接呼ぶ）。</summary>
    internal async Task RefreshAsync()
    {
        if (_sample)
            return;
        _status = _readStatus();
        if (_status is not { Port: { } port, Key: { } key })
        {
            _client?.Dispose();
            _client = null;
            _clientFor = null;
            RenderStopped();
            return;
        }
        if (_clientFor != (port, key))
        {
            _client?.Dispose();
            _client = new RemoteAdminClient(port, key);
            _clientFor = (port, key);
            _settingsFilled = false;
        }
        try
        {
            _state = await _client!.StateAsync();
        }
        catch (RemoteAdminException e)
        {
            _statusText.Text = e.Message;
            _statusText.Foreground = _danger;
            return;
        }
        Render(_state);
        RenderGame(GameStream.IsInstalled, GameStream.IsInstalling, GameStream.Problem);
        await RefreshHistoryAsync();
    }

    private void RenderStopped()
    {
        var starting = DateTime.UtcNow - _startRequestedAt < TimeSpan.FromSeconds(30) && _status is null;
        _statusText.Text = starting ? "起動しています…"
            : _status?.StartError ?? "サーバーが止まっています。起動すると、スマホから見られるようになります";
        _statusText.Foreground = starting ? _sub : _danger;
        _serverButton.Content = _status is null ? "サーバーを起動" : "サーバーを再起動";
        _serverButton.Visibility = Visibility.Visible;
        _serverButton.IsEnabled = !starting;
        _pauseButton.Visibility = Visibility.Collapsed;
        _body.Visibility = Visibility.Collapsed;
    }

    /// <summary>管理 API の状態を描く（テストでは見本の状態で直接呼ぶ）。</summary>
    internal void Render(JsonObject s)
    {
        _body.Visibility = Visibility.Visible;
        var paused = Bool(s, "paused");
        var port = s["port"] is JsonValue pv && pv.TryGetValue<int>(out var pi) ? pi : 0;
        _statusText.Text = paused
            ? "一時停止中：スマホからは見られません"
            : $"動いています（ポート {port}・版 {Str(s, "version")}）";
        _statusText.Foreground = paused ? _danger : _good;
        _pauseButton.Visibility = Visibility.Visible;
        _pauseButton.Content = paused ? "一時停止をやめる" : "一時停止する";
        _serverButton.Content = "サーバーを再起動";
        _serverButton.IsEnabled = true;
        _serverButton.Visibility = _restartNeeded ? Visibility.Visible : Visibility.Collapsed;

        RenderPair(s);
        RenderDevices(s);
        RenderRoots(s);
        RenderShelf(s);
        RenderPc(s, port);
        if (!_settingsFilled)
        {
            _serverName.Text = Str(s, "serverName");
            _port.Text = port.ToString(CultureInfo.InvariantCulture);
            _ffmpeg.Text = s["ffmpeg"] is JsonObject ff ? Str(ff, "configured") : "";
            _settingsFilled = true;
        }
        _updatingChecks = true;
        _autostart.IsChecked = Bool(s, "autostart");
        _hideR18.IsChecked = Bool(s, "shelfHideR18");
        _updatingChecks = false;
    }

    private void RenderPair(JsonObject s)
    {
        _pairPanel.Children.Clear();
        if (s["pair"] is JsonObject pair)
        {
            var code = Str(pair, "code");
            var expires = DateTimeOffset.FromUnixTimeMilliseconds(pair["expiresAt"] is JsonValue v && v.TryGetValue<long>(out var ms) ? ms : 0).ToLocalTime();
            _pairPanel.Children.Add(Text(code.Length == 6 ? $"{code[..3]} {code[3..]}" : code, 40, _accent, FontWeights.Bold));
            _pairPanel.Children.Add(Wrap($"{expires:HH:mm} まで使えます。つなぎ終わると消えます。", _sub));
            var cancel = MakeButton("やめる");
            cancel.HorizontalAlignment = HorizontalAlignment.Left;
            cancel.Margin = new Thickness(0, 6, 0, 0);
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
        var devices = (s["devices"] as JsonArray ?? []).OfType<JsonObject>().ToList();
        if (devices.Count == 0)
        {
            _devicesPanel.Children.Add(Wrap("まだありません。", _sub));
            return;
        }
        foreach (var d in devices)
        {
            var id = d["id"] is JsonValue iv && iv.TryGetValue<long>(out var l) ? l : 0;
            var name = Str(d, "name");
            var revoked = Bool(d, "revoked");
            var last = d["lastSeen"] is JsonValue v && v.TryGetValue<long>(out var ms) && ms > 0
                ? DateTimeOffset.FromUnixTimeMilliseconds(ms).ToLocalTime().ToString("M/d HH:mm", CultureInfo.InvariantCulture)
                : "まだ";
            var info = new StackPanel();
            info.Children.Add(Text(name, 15, revoked ? _sub : _ink, FontWeights.SemiBold));
            info.Children.Add(Text(revoked ? "使えなくしています" : $"最後につないだ日時：{last}", 13, revoked ? _danger : _sub));
            var toggle = MakeButton(revoked ? "使えるようにする" : "使えなくする");
            toggle.Click += async (_, _) => await RunAsync(c => c.SetDeviceRevokedAsync(id, !revoked));
            var remove = MakeButton("削除");
            remove.Content = DeleteLabel("削除");
            remove.Click += async (_, _) =>
            {
                if (Confirm($"「{name}」を削除しますか？\n\nもう一度使うには、つなぎ直す（コードを入れる）必要があります。"))
                    await RunAsync(c => c.RemoveDeviceAsync(id));
            };
            _devicesPanel.Children.Add(Row(info, toggle, remove));
        }
    }

    private void RenderRoots(JsonObject s)
    {
        _rootsPanel.Children.Clear();
        foreach (var r in (s["roots"] as JsonArray ?? []).OfType<JsonObject>())
        {
            var id = r["id"] is JsonValue iv && iv.TryGetValue<long>(out var l) ? l : 0;
            var name = Str(r, "name");
            var info = new StackPanel();
            info.Children.Add(Text(name, 15, _ink, FontWeights.SemiBold));
            var path = Text(Str(r, "path"), 13, _sub);
            path.TextTrimming = TextTrimming.CharacterEllipsis;
            path.ToolTip = Str(r, "path");
            info.Children.Add(path);
            var write = Check("スマホから書き込める");
            write.IsChecked = Bool(r, "writable");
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
            remove.Click += async (_, _) =>
            {
                if (Confirm($"「{name}」を公開フォルダーから外しますか？\n\nフォルダーの中身は消えません。"))
                    await RunAsync(c => c.RemoveRootAsync(id));
            };
            _rootsPanel.Children.Add(Row(info, rename, remove));
        }
        var add = MakeButton("フォルダーを足す…", primary: true);
        add.HorizontalAlignment = HorizontalAlignment.Left;
        add.Margin = new Thickness(0, 10, 0, 0);
        add.Click += async (_, _) =>
        {
            var dialog = new Microsoft.Win32.OpenFolderDialog { Title = "スマホに見せるフォルダーを選ぶ" };
            var picked = Window.GetWindow(this) is { } owner ? dialog.ShowDialog(owner) : dialog.ShowDialog();
            if (picked == true)
                await RunAsync(c => c.AddRootAsync(dialog.FolderName, null, writable: false));
        };
        _rootsPanel.Children.Add(add);
    }

    private void RenderShelf(JsonObject s)
    {
        _shelfPanel.Children.Clear();
        if (!Bool(s, "shelf"))
            _shelfPanel.Children.Add(Wrap("スマホに漫画を見せられません：" + (_status?.ShelfProblem ?? "MediaShelf のライブラリを開けません"), _danger));
    }

    private void RenderPc(JsonObject s, int port)
    {
        _pcPanel.Children.Clear();
        var lan = NetworkHost.LanAddresses(NetworkHost.ReadAdapters());
        _pcPanel.Children.Add(Text("家の Wi-Fi から", 13, _sub));
        _pcPanel.Children.Add(Selectable(lan.Count == 0 ? "（家の LAN のアドレスが見つかりません）" : string.Join("\n", lan.Select(ip => $"http://{ip}:{port}/"))));
        _pcPanel.Children.Add(Text("外出先から（Tailscale）", 13, _sub, margin: new Thickness(0, 10, 0, 0)));
        if (s["tailscale"] is JsonObject ts)
        {
            _pcPanel.Children.Add(Selectable(Str(ts, "address")));
            _pcPanel.Children.Add(Wrap($"iPhone のブラウザーで使うときは、PC で「tailscale serve --bg {port}」を一度実行し、出てきた https://… のアドレスを開きます。", _sub));
        }
        else
        {
            _pcPanel.Children.Add(Wrap("Tailscale が動いていません。外出先から見るには、PC とスマホに Tailscale を入れて、同じアカウントでログインします。", _sub));
        }
        var ff = s["ffmpeg"] as JsonObject;
        var found = ff is not null && Bool(ff, "found");
        var version = Str(ff, "version");
        var ffText = found
            ? $"ffmpeg：見つかりました（{(version.Length > 0 ? version : "版は不明")}）"
            : "ffmpeg：見つかりません（HEIC の写真・動画のサムネイルと低画質版が作れません）";
        _pcPanel.Children.Add(Text(ffText, 13, found ? _sub : _danger, margin: new Thickness(0, 10, 0, 0)));
    }

    // ---- スマホでゲームを遊ぶ（2026-12-17） ----

    private readonly StackPanel _gamePanel = new();
    private (bool, bool, string)? _gameShown;

    private void RenderGame(bool installed, bool installing, string problem)
    {
        if (_gameShown == (installed, installing, problem))
            return;
        _gameShown = (installed, installing, problem);
        _gamePanel.Children.Clear();
        _gamePanel.Children.Add(Text(installed ? "Sunshine：入っています" : installing ? "Sunshine：入れています…（Windows の許可が出たら「はい」を押してください）" : "Sunshine：この PC に入っていません", 13, installed ? _ink : _sub,
            margin: new Thickness(0, 8, 0, 0)));
        if (problem.Length > 0)
            _gamePanel.Children.Add(Wrap(problem, _danger));
        var buttons = new WrapPanel { Margin = new Thickness(0, 8, 0, 0) };
        if (installed)
        {
            buttons.Children.Add(Open("Sunshine の設定を開く", GameStream.SetupAddress));
            _gamePanel.Children.Add(Wrap("はじめて使うときは、Sunshine の設定で名前とパスワードを決めます。スマホの Moonlight でこの PC を選ぶと数字が出るので、Sunshine の設定の「PIN」に入れるとつながります。", _sub));
            _gamePanel.Children.Add(Wrap("設定のページは、この PC の中だけのページです。ブラウザーが証明書の警告を出しますが、「詳細」から開けます。", _sub));
        }
        else
        {
            var install = MakeButton(installing ? "入れています…" : "Sunshine を入れる");
            install.Click += async (_, _) =>
            {
                if (!Confirm("この PC に Sunshine を入れます。\n\n・配布元：LizardByte（オープンソース。ライセンスは GPL-3.0）\n・Windows の winget で入れます。途中で Windows の許可が出ます\n・Windows の起動と一緒に動き、家の中の機器から画面を見られるようになります（PIN でつないだ機器だけ）"))
                    return;
                var work = GameStream.InstallAsync();
                RenderGame(GameStream.IsInstalled, GameStream.IsInstalling, GameStream.Problem);
                await work;
                RenderGame(GameStream.IsInstalled, GameStream.IsInstalling, GameStream.Problem);
            };
            (install.IsEnabled, install.Margin) = (!installing, new Thickness(0, 0, 8, 0));
            buttons.Children.Add(install);
            buttons.Children.Add(Open("配布ページを開く", GameStream.ReleasesAddress));
        }
        _gamePanel.Children.Add(buttons);
        _gamePanel.Children.Add(Wrap("スマホには、App Store か Google Play で「Moonlight Game Streaming」を入れます。MediaShelf Go の「ツール › ゲームを遊ぶ準備」からも開けます。", _sub));

        Button Open(string label, string address)
        {
            var button = MakeButton(label);
            button.Margin = new Thickness(0, 0, 8, 0);
            button.Click += (_, _) =>
            {
                try { using var _ = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(address) { UseShellExecute = true }); }
                catch (System.ComponentModel.Win32Exception) { Show("ブラウザーを開けませんでした。\n" + address); }
            };
            return button;
        }
    }

    private async Task RefreshHistoryAsync()
    {
        if (_client is null)
            return;
        JsonObject h;
        try { h = await _client.HistoryAsync(20); }
        catch (RemoteAdminException) { return; }
        RenderHistory(h);
    }

    /// <summary>転送の記録を描く（テストでは見本で直接呼ぶ）。</summary>
    internal void RenderHistory(JsonObject h)
    {
        _historyPanel.Children.Clear();
        var items = (h["items"] as JsonArray ?? []).OfType<JsonObject>().ToList();
        if (items.Count == 0)
        {
            _historyPanel.Children.Add(Wrap("まだありません。", _sub));
            return;
        }
        foreach (var i in items)
        {
            var at = i["at"] is JsonValue v && v.TryGetValue<long>(out var ms) ? DateTimeOffset.FromUnixTimeMilliseconds(ms).ToLocalTime().ToString("M/d HH:mm", CultureInfo.InvariantCulture) : "";
            var dir = Str(i, "direction") == "up" ? "受け取り" : "送り";
            var status = Str(i, "status");
            var ok = status is "sent" or "saved" or "skipped" or "exists";
            var note = status switch { "" or "sent" or "saved" => "", "skipped" or "exists" => "（同じものがあるので省いた）", "failed" => "（失敗）", _ => $"（{status}）" };
            _historyPanel.Children.Add(Text($"{at}  {Str(i, "deviceName")}  {dir}  {Str(i, "name")}{note}", 13, ok ? _ink : _danger));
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
        // 2026-12-01: 前の「棚（漫画）」のカードから移した
        panel.Children.Add(_hideR18);
        panel.Children.Add(Labeled("スマホに見せる PC の名前", _serverName));
        panel.Children.Add(Labeled("ポート（変えたら再起動）", _port));
        panel.Children.Add(Labeled("ffmpeg の場所（空なら PATH から探す）", _ffmpeg));
        var save = MakeButton("保存", primary: true);
        save.HorizontalAlignment = HorizontalAlignment.Left;
        save.Margin = new Thickness(0, 12, 0, 0);
        save.Click += async (_, _) =>
        {
            var changes = new JsonObject { ["serverName"] = _serverName.Text, ["ffmpegPath"] = _ffmpeg.Text };
            if (!int.TryParse(_port.Text.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var p))
            {
                Show("ポートは数字で入れてください（1024〜65535）");
                return;
            }
            if (_state?["port"] is not JsonValue old || !old.TryGetValue<int>(out var oldPort) || p != oldPort)
                changes["port"] = p;
            await RunAsync(async c =>
            {
                var r = await c.SettingsAsync(changes);
                if (r["restartNeeded"] is JsonValue rv && rv.TryGetValue<bool>(out var need) && need)
                    _restartNeeded = true;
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
            Show(e.Message);
        }
        await RefreshAsync();
    }

    private void Show(string message)
    {
        if (Window.GetWindow(this) is { } owner)
            MessageBox.Show(owner, message, "スマホから見る", MessageBoxButton.OK, MessageBoxImage.Information);
        else
            MessageBox.Show(message, "スマホから見る", MessageBoxButton.OK, MessageBoxImage.Information);
    }

    private bool Confirm(string message) =>
        (Window.GetWindow(this) is { } owner
            ? MessageBox.Show(owner, message, "スマホから見る", MessageBoxButton.OKCancel, MessageBoxImage.Question)
            : MessageBox.Show(message, "スマホから見る", MessageBoxButton.OKCancel, MessageBoxImage.Question)) == MessageBoxResult.OK;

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
        body.Children.Add(Text(label, 14, _ink));
        body.Children.Add(box);
        body.Children.Add(buttons);
        var dialog = new Window
        {
            Owner = Window.GetWindow(this), Title = "スマホから見る", Content = body, SizeToContent = SizeToContent.WidthAndHeight, MinWidth = 380,
            ResizeMode = ResizeMode.NoResize, WindowStartupLocation = WindowStartupLocation.CenterOwner, Background = _card, Foreground = _ink,
            FontSize = 14,
        };
        ok.IsDefault = true;
        cancel.IsCancel = true;
        ok.Click += (_, _) => dialog.DialogResult = true;
        dialog.Loaded += (_, _) => { box.Focus(); box.SelectAll(); };
        return dialog.ShowDialog() == true ? box.Text.Trim() : null;
    }

    // ---- 部品 ----

    // 本体のテーマはアプリ全体の資源には入っていない（画面ごとに読む）ので、ここでも読む（2026-12-15: 前はアプリ全体から探していて、
    // いつも見つからず、この画面だけ前の配色と別の形のボタンで描いていた）。色と見た目は作ったスレッドのものなので、スレッドごとに持つ
    [ThreadStatic] private static ResourceDictionary? _theme;
    private static ResourceDictionary Theme => _theme ??= new ResourceDictionary { Source = new Uri("/MediaShelf;component/Themes/Theme.xaml", UriKind.Relative) };

    private static Brush B(string key) => (Brush)Theme[key];

    private static string Str(JsonObject? o, string key) => o?[key] is JsonValue v && v.TryGetValue<string>(out var s) ? s : "";

    private static bool Bool(JsonObject? o, string key) => o?[key] is JsonValue v && v.TryGetValue<bool>(out var b) && b;

    private static TextBlock Text(string text, double size, Brush color, FontWeight? weight = null, Thickness? margin = null) => new()
    {
        Text = text, FontSize = size, Foreground = color, FontWeight = weight ?? FontWeights.Normal, Margin = margin ?? new Thickness(0, 2, 0, 2),
    };

    private static TextBlock Wrap(string text, Brush color) => new()
    {
        Text = text, FontSize = 13, Foreground = color, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 4, 0, 4), LineHeight = 20,
    };

    private TextBox Selectable(string text) => new()
    {
        Text = text, IsReadOnly = true, BorderThickness = new Thickness(0), Background = Brushes.Transparent, FontSize = 14,
        Foreground = _ink, CaretBrush = _ink, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 2, 0, 2),
    };

    private TextBox Input(double width = double.NaN) => new()
    {
        Width = width, FontSize = 14, Padding = new Thickness(8, 5, 8, 5), Margin = new Thickness(0, 4, 0, 0),
        Background = _input, Foreground = _ink, CaretBrush = _ink, BorderBrush = _line, BorderThickness = new Thickness(1),
        HorizontalAlignment = double.IsNaN(width) ? HorizontalAlignment.Stretch : HorizontalAlignment.Left,
    };

    private CheckBox Check(string text) => new()
    {
        Content = new TextBlock { Text = text, FontSize = 14, TextWrapping = TextWrapping.Wrap }, Foreground = _ink, VerticalContentAlignment = VerticalAlignment.Center,
    };

    /// <summary>ボタン（本体のテーマの PrimaryButton・GhostButton）。</summary>
    private static Button MakeButton(string text, bool primary = false) => new()
    {
        Content = text, FontSize = 14, Margin = new Thickness(6, 0, 0, 0), MinWidth = 72, Style = (Style)Theme[primary ? "PrimaryButton" : "GhostButton"],
    };

    /// <summary>消すボタンの中身（赤いごみ箱と文字。ほかの画面の「ごみ箱へ」と同じ形）。</summary>
    private StackPanel DeleteLabel(string text) => new()
    {
        Orientation = Orientation.Horizontal,
        Children =
        {
            new TextBlock { Text = "\uE74D", FontFamily = (FontFamily)Theme["IconFont"], FontSize = 14, Foreground = _danger, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 6, 0) },
            new TextBlock { Text = text, VerticalAlignment = VerticalAlignment.Center },
        },
    };

    private FrameworkElement Labeled(string label, Control input)
    {
        var p = new StackPanel { Margin = new Thickness(0, 12, 0, 0) };
        p.Children.Add(Text(label, 13, _sub));
        p.Children.Add(input);
        return p;
    }

    private Border Card(string title, FrameworkElement body, string? note)
    {
        var p = new StackPanel();
        p.Children.Add(Text(title, 16, _ink, FontWeights.SemiBold, new Thickness(0, 0, 0, 4)));
        if (note is not null)
            p.Children.Add(Wrap(note, _sub));
        p.Children.Add(body);
        return new Border
        {
            Child = p, Background = _card, CornerRadius = new CornerRadius(16),
            Padding = new Thickness(16, 12, 16, 14),
        };
    }

    private static Grid Row(FrameworkElement info, Button a, Button b)
    {
        var g = new Grid { Margin = new Thickness(0, 6, 0, 6) };
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        Grid.SetColumn(info, 0);
        Grid.SetColumn(a, 1);
        Grid.SetColumn(b, 2);
        a.VerticalAlignment = VerticalAlignment.Center;
        b.VerticalAlignment = VerticalAlignment.Center;
        g.Children.Add(info);
        g.Children.Add(a);
        g.Children.Add(b);
        return g;
    }
}
