using System.Globalization;
using System.IO;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using MediaShelf.App.ViewModels;
using MediaShelf.App.Views;
using MediaShelf.Creating;

namespace MediaShelf.App.Create;

/// <summary>
/// 設定の「作る」の節（2026-12-16。Kiln の設定を移したもの）。値は生成の記録（kiln.db）の設定にあり、生成エンジンも同じものを読む。
/// 変えたらすぐに書く。生成エンジンに頼むもの（動作の確認・モデルの一覧・バックアップなど）は、押したときだけ起動する。
/// </summary>
internal sealed partial class CreateSettings
{
    private sealed record BackupManifest(string? CreatedAt);

    private sealed record BackupEntry(string Dir, JsonElement Manifest);

    private sealed record WorkDirChanged(int Left);

    private readonly ShellViewModel _shell;
    private readonly CreateHub _hub;
    private readonly FrameworkElement _owner;
    private readonly FormParts _parts;

    public CreateSettings(FrameworkElement owner, ShellViewModel shell, CreateHub hub)
    {
        (_owner, _shell, _hub) = (owner, shell, hub);
        _parts = new FormParts(owner, () => { });
        if (!hub.IsReady)
        {
            var group = Group("作る", "準備が終わると、ここで設定できます");
            Row(group, "準備", "「生成」の画面に、手順があります", _parts.Button("準備の画面を開く", () => shell.OpenCreatePage(ShellViewModel.GenerateLabel)));
            return;
        }
        Check();
        Engine();
        Comfy();
        Llm();
        Venice();
        Quality();
        Finish();
        Video();
        Data();
        Heat();
        Sites();
        Apps();
    }

    public List<SettingsGroup> Groups { get; } = [];

    // ---- 部品 ----

    /// <param name="detail">節の下の「詳しい設定を出す」を押すまで出さない（初めのままで使えるもの）。</param>
    private SettingsRows Group(string title, string note = "", string words = "", string help = "", bool detail = false)
    {
        var rows = new SettingsRows();
        var group = new SettingsGroup { Header = title, Note = note, Words = words, Help = help, Content = rows };
        SettingsSearch.SetDetail(group, detail);
        Groups.Add(group);
        return rows;
    }

    private static SettingsRow Row(Panel to, string name, string note, FrameworkElement control, string help = "", bool field = false)
    {
        if (control is Button b)
            b.Margin = default;
        AutomationProperties.SetName(control, name);
        var row = new SettingsRow { Header = name, Note = note, Help = help, Content = control, IsField = field };
        to.Children.Add(row);
        return row;
    }

    private static StackPanel Buttons(params Button[] buttons)
    {
        var row = new StackPanel { Orientation = Orientation.Horizontal };
        foreach (var b in buttons)
        {
            b.Margin = new Thickness(row.Children.Count == 0 ? 0 : 8, 0, 0, 0);
            row.Children.Add(b);
        }
        return row;
    }

    /// <summary>いま足した行を「詳しい設定」に畳む（初めのままで使えるもの）。</summary>
    private static void Fold(Panel rows) => SettingsSearch.SetDetail(rows.Children[^1], true);

    private void Save(string key, JsonNode? value)
    {
        if (_hub.SetSetting(key, value) is { } error)
            _shell.StatusText = "設定を保存できませんでした: " + error;
    }

    private void Switch(Panel to, string name, string key, bool fallback, string note = "", string help = "")
    {
        var box = new SettingsSwitch { Content = name, Note = note, Help = help, IsChecked = _hub.Setting(key, fallback) };
        box.Click += (_, _) => Save(key, box.IsChecked == true);
        to.Children.Add(box);
    }

    private void Number(Panel to, string name, string key, double fallback, double min, double max, string note = "", string help = "", bool whole = true)
    {
        var host = new StackPanel();
        double? value = _hub.Setting(key, fallback);
        _parts.Number(host, name, min, max, () => value, v =>
        {
            var next = whole ? Math.Round(v!.Value) : v!.Value;
            if (next != value)
                Save(key, whole ? JsonValue.Create((long)next) : JsonValue.Create(next));
            value = next;
        }, width: 90);
        Row(to, name, note, host, help);
    }

    private void Choice(Panel to, string name, string key, string fallback, (string, string)[] options, string note = "", string help = "")
    {
        var host = new StackPanel { MinWidth = 220 };
        var value = _hub.Setting(key, fallback);
        _parts.Pick(host, name, () => options, () => value, v => Save(key, value = v));
        Row(to, name, note, host, help);
    }

    /// <summary>文字の欄。欄を離れたときに書く。</summary>
    private TextBox Field(Panel to, string name, string key, string hint, string help = "", string note = "", string fallback = "")
    {
        var box = new TextBox { Style = _parts.Style("Field"), Tag = hint, Text = _hub.Setting(key, fallback) };
        box.LostKeyboardFocus += (_, _) =>
        {
            if (box.Text.Trim() != _hub.Setting(key, fallback))
                Save(key, box.Text.Trim());
        };
        Row(to, name, note, box, help, field: true);
        return box;
    }

    private void Folder(Panel to, string name, string key, string hint, string help, Func<string, string?>? check = null)
    {
        var line = new DockPanel();
        var box = new TextBox { Style = _parts.Style("Field"), Tag = hint, Text = _hub.Setting(key, ""), IsReadOnly = true };
        var clear = _parts.Button("空にする", () => Set(""));
        var pick = _parts.Button("選ぶ", () =>
        {
            if (_shell.PickCreateFolder(name + "を選ぶ") is { } dir)
                Set(dir);
        });
        foreach (var b in new[] { clear, pick })
        {
            b.Margin = new Thickness(8, 0, 0, 0);
            DockPanel.SetDock(b, Dock.Right);
            line.Children.Add(b);
        }
        line.Children.Add(box);
        Row(to, name, "", line, help, field: true);

        void Set(string dir)
        {
            if (dir.Length > 0 && check?.Invoke(dir) is { } why)
            {
                _shell.StatusText = why;
                return;
            }
            Save(key, dir);
            box.Text = dir;
        }
    }

    private bool _busy;

    /// <summary>生成エンジンに頼む（その間、押したボタンを止める）。</summary>
    private Button Ask(string text, string doing, Func<Task> work)
    {
        Button button = null!;
        button = _parts.Button(text, async () =>
        {
            if (_busy)
            {
                _shell.StatusText = "前に押したことをしています。終わってから、もう一度押してください";
                return;
            }
            (_busy, button.IsEnabled, button.Content) = (true, false, doing);
            try
            {
                if (await _hub.TryAsync(work) is { } error)
                    _shell.StatusText = error;
            }
            finally { (_busy, button.IsEnabled, button.Content) = (false, true, text); }
        });
        return button;
    }

    // ---- まとまり ----

    private void Check()
    {
        var rows = Group("動作の確認", "生成エンジン・ComfyUI・ローカルLLM・GPUが使えるかを確かめます", "診断 うまく動かない");
        var result = _parts.Text(new StackPanel(), "Sub");
        ((StackPanel)result.Parent).Children.Clear();
        result.Margin = new Thickness(16, 4, 16, 12);
        var last = "";
        Row(rows, "状態", "", Buttons(Ask("確かめる", "確かめています…", async () =>
        {
            var checks = await _hub.CallAsync<DoctorCheck[]>("run_doctor");
            last = string.Join("\n", checks.Select(c => $"{c.Level switch { "ok" => "○", "warn" => "△", "info" => "・", _ => "×" }} {c.Label}：{c.Detail}" + (c.Fix.Length > 0 ? $"\n　→ {c.Fix}" : "")));
            result.Text = last;
            if (result.Parent is null)
                rows.Children.Add(result);
        }), _parts.Button("結果をコピー", () => _shell.StatusText = last.Length == 0 ? "先に「確かめる」を押してください" : CreatePages.Copy(last) ? "結果をコピーしました" : "コピーできませんでした")));
    }

    private void Engine()
    {
        var rows = Group("生成エンジン", "生成するときだけ起動します", "kiln-engine 停止 起動", detail: true);
        var host = new StackPanel { MinWidth = 220 };
        var minutes = _hub.IdleMinutes.ToString(CultureInfo.InvariantCulture);
        _parts.Pick(host, "止めるまでの時間", () => [("5", "5分"), ("10", "10分"), ("30", "30分"), ("60", "1時間"), ("0", "止めない（MediaShelfを閉じるまで）")], () => minutes, v => _hub.IdleMinutes = int.Parse(minutes = v, CultureInfo.InvariantCulture));
        Row(rows, "生成が終わってから止めるまで", "動いている間は、次の生成をすぐに始められます", host);
        Row(rows, "今すぐ止める", "ComfyUIもいっしょに止まり、GPUのメモリが空きます", _parts.Button("止める", async () =>
        {
            if (_hub.Unfinished is var (now, lost) && !_shell.ConfirmCreate(now + "生成エンジンを止めますか？", lost, [], "止める"))
                return;
            await _hub.Engine.StopAsync(TimeSpan.FromSeconds(15));
            _shell.StatusText = "生成エンジンを止めました";
        }));
    }

    private void Comfy()
    {
        var rows = Group("ComfyUI", "画像と動画を実際に作るプログラムです", "接続 起動 ポート");
        Folder(rows, "ComfyUIの場所", "comfy_dir", "未設定", "models フォルダーを含むフォルダーです。モデルの一覧・ダウンロードの置き先もここになります。");
        Switch(rows, "必要なときに自動で起動する", "launch.auto_start", true);
        Fold(rows);
        Field(rows, "起動するもの", "launch.command", "空なら、場所から自動で決めます", "run_nvidia_gpu.bat や python.exe など。");
        Fold(rows);
        Field(rows, "起動するときの引数", "launch.args", "--lowvram", "空白で区切ります。");
        Fold(rows);
        Field(rows, "つなぐ先", "comfy_url", "http://127.0.0.1:8188", "ほかのポートで動かしているときに変えます。", fallback: "http://127.0.0.1:8188");
        Fold(rows);
        SettingsRow version = null!;
        Button back = null!;
        string Now() => ComfyUpdate.VersionOf(_hub) is { } v ? "今の版は " + v : "今の版は分かりません";
        Button Swap(string text, Func<ShellViewModel, CreateHub, Task<bool>> work) => _parts.Button(text, async () =>
        {
            if (await work(_shell, _hub))
                (version.Note, back.IsEnabled) = (Now(), ComfyUpdate.HasPrevious(_hub));
        });
        back = Swap("前の版に戻す", ComfyUpdate.RevertAsync);
        (back.IsEnabled, back.ToolTip) = (ComfyUpdate.HasPrevious(_hub), "更新したあと、1回だけ戻せます");
        ToolTipService.SetShowOnDisabled(back, true);
        version = Row(rows, "ComfyUIの版", Now(), Buttons(Swap("更新する", ComfyUpdate.UpdateAsync), back),
            "動くことを確かめた版に更新します。自動では更新しません。前の版は、次に更新するまで1つだけ残します。自分で用意したComfyUIは更新しません。");
    }

    private void Apps()
    {
        var rows = Group("ほかのアプリ", "Denebなど、このPCのほかのアプリから生成を頼めるようにします", "依頼 API 連携 Deneb", detail: true);
        var file = CreateHub.AppRequestsFile;
        var box = new SettingsSwitch
        {
            Content = "ほかのアプリからの生成の依頼を受ける", IsChecked = MediaShelf.Remote.Desk.AppDoor.IsOn(file),
            Note = "「スマホから見る」が動いている間、このPCの中からだけ受けます",
            Help = "できた画像は生成結果に入れず、7日で消えます。頼んだアプリが自分の側に保存します。切ると鍵を消すので、入れ直したあとは新しい鍵になります。",
        };
        box.Click += (_, _) =>
        {
            try { MediaShelf.Remote.Desk.AppDoor.Set(file, box.IsChecked == true); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                box.IsChecked = MediaShelf.Remote.Desk.AppDoor.IsOn(file);
                _shell.StatusText = "設定を変えられませんでした: " + e.Message;
            }
        };
        rows.Children.Add(box);
    }

    private void Llm()
    {
        var rows = Group("ローカルLLM", "日本語からプロンプトを考える・言葉で直す・画像を見て動きを考えるのに使います（なくても生成はできます）", "Ollama LM Studio AI");
        Choice(rows, "使うもの", "llm.provider", "ollama", [("ollama", "Ollama"), ("open_ai_compatible", "LM Studio など（OpenAI互換）")]);
        Field(rows, "つなぐ先", "llm.base_url", "http://127.0.0.1:11434", fallback: "http://127.0.0.1:11434");
        var words = Field(rows, "プロンプトを考えるモデル", "llm.model", "未設定");
        var eyes = Field(rows, "画像を見るモデル", "vision_model", "未設定（画像を見る機能を使いません）");
        Button list = null!;
        list = Ask("一覧から選ぶ", "調べています…", async () =>
        {
            var names = await _hub.CallAsync<string[]>("llm_models", new { config = _hub.Setting<JsonObject?>("llm", null) ?? EngineDefaults.Of("llm") });
            var menu = CreatePages.Menu(list);
            foreach (var (title, box, key) in new[] { ("プロンプトを考えるモデル", words, "llm.model"), ("画像を見るモデル", eyes, "vision_model") })
            {
                var sub = new MenuItem { Header = title };
                foreach (var name in names)
                    CreatePages.Add(sub, name, () =>
                    {
                        Save(key, name);
                        box.Text = name;
                    }, box.Text == name);
                menu.Items.Add(sub);
            }
            if (names.Length == 0)
                _shell.StatusText = "モデルがまだ入っていません";
            else
                menu.IsOpen = true;
        });
        Row(rows, "入っているモデル", "", list);
        Switch(rows, "使い終わったらGPUのメモリから降ろす", "llm.unload_after", true, "切ると速くなりますが、画像の生成に使えるメモリが減ります");
        Fold(rows);
    }

    private void Quality()
    {
        var rows = Group("生成と品質チェック", "", "枚数 破綻 タグ ネガティブ", detail: true);
        Number(rows, "いつもの枚数", "default_target", 4, 1, 200, "「生成」の画面で、初めに入れておく枚数です");
        Number(rows, "試す回数の上限", "attempts_factor", 5, 1, 50, "枚数の何倍まで試すか");
        Number(rows, "始めるのに必要なVRAMの空き（GB）", "min_vram_gb", 6, 0, 48, "足りない間は待ちます。0なら確かめません", whole: false);
        Switch(rows, "写っているものをタグで確かめる", "tagger.enabled", true, "ComfyUIにWD14 Taggerが入っているときだけ働きます");
        Number(rows, "プロンプトとの一致の下限", "gate.min_match_rate", 0.6, 0, 1, "これより低い画像は「指示不足」で除きます", whole: false);
        Switch(rows, "破綻を見分けるモデルを使う", "use_crack_model", true);
        Row(rows, "破綻の見分け方を学習する", "WD14 Taggerでタグの付いた画像の、採用・破綻の判定から学びます（20枚ずつ以上）", Ask("学習する", "学習しています…", async () =>
        {
            var made = await _hub.CallAsync<TrainSummary>("train_crack_model");
            _shell.StatusText = $"採用 {made.Fired:N0} 枚・破綻 {made.Cracked:N0} 枚から学習しました。" + (made.HoldoutSize > 0 ? $"取り分けた {made.HoldoutSize:N0} 枚での正解は {made.HoldoutAccuracy:P0} です" : "");
        }), "直した判定も使うので、ときどき学習し直すと、あなたの好みに近づきます。");
        var tags = new TextBox { Style = _parts.Style("Field"), Tag = "extra fingers, bad hands", Text = string.Join(", ", _hub.Setting<string[]>("defect_tags", [])) };
        tags.LostKeyboardFocus += (_, _) =>
        {
            var next = PromptText.Tags(tags.Text);
            if (!next.SequenceEqual(_hub.Setting<string[]>("defect_tags", [])))
                Save("defect_tags", new JsonArray([.. next.Select(t => (JsonNode?)t)]));
        };
        Row(rows, "見つけたら除くタグ", "", tags, "画像からこのタグが見つかったら「破綻」で除きます。", field: true);
    }

    private void Finish()
    {
        var rows = Group("仕上げと書き出し", "", "アップスケール 形式 JPEG WebP ワークフロー", detail: true);
        Number(rows, "アップスケールの倍率", "upscale_factor", 2, 1, 8, whole: false);
        Field(rows, "アップスケールのモデル", "upscale_model", "空なら、入っているものの先頭");
        Choice(rows, "書き出しの形式", "export.format", "png", [("png", "PNG"), ("jpeg", "JPEG"), ("webp", "WebP")]);
        Number(rows, "JPEGの画質", "export.jpeg_quality", 92, 1, 100);
        Number(rows, "書き出す長い辺（px）", "export.long_edge", 0, 0, 16384, "0ならそのままの大きさ");
        Switch(rows, "生成の設定を画像に残す", "export.keep_metadata", false, "切ると、書き出した画像からプロンプトなどを除きます");
        Switch(rows, "アップスケールしたものを書き出す", "export.prefer_upscaled", true);
        Folder(rows, "書き出し先", "export_dir", "空なら、生成のデータの exports", "「書き出す」で置く場所です。");
        Row(rows, "ワークフローを取り込む", "ComfyUIの「API形式で保存」のJSON", Ask("選ぶ", "取り込んでいます…", async () =>
        {
            var dialog = new Microsoft.Win32.OpenFileDialog { Filter = "ワークフロー（API形式のJSON）|*.json", Title = "ワークフローを選ぶ" };
            if (dialog.ShowDialog() != true)
                return;
            await _hub.CallAsync("import_workflow", new { name = Path.GetFileNameWithoutExtension(dialog.FileName), json = await File.ReadAllTextAsync(dialog.FileName) });
            _shell.StatusText = "ワークフローを取り込みました。「生成」の「生成の値」で選べます";
        }));
    }

    private void Video()
    {
        var rows = Group("動画（img2vid・txt2vid）", "", "Wan 動き", detail: true);
        Choice(rows, "いつもの画質", "rokuro.tier", "standard", [("trial", "試し"), ("standard", "標準"), ("high", "高画質")]);
        Number(rows, "いつもの本数", "rokuro.count", 1, 1, 8);
        Number(rows, "始めるのに必要なVRAMの空き（GB）", "rokuro.min_vram_gb", 9, 0, 48, whole: false);
        Switch(rows, "動きが空なら、画像を見て考える", "rokuro.auto_suggest", true);
    }

    private void Data()
    {
        var rows = Group("保存先とデータ", "", "フォルダー バックアップ 復元 片付け 退避先");
        Row(rows, "生成した画像の置き場", _hub.Store.WorkDir, Buttons(_parts.Button("開く", async () => await CreatePages.OpenFolderAsync(_shell, _hub.Store.WorkDir)), Ask("変える", "移しています…", async () =>
        {
            if (_shell.PickCreateFolder("生成した画像の新しい置き場を選ぶ") is not { } dir
                || !_shell.ConfirmCreate("生成した画像の置き場を変えますか？", "今ある画像と動画も、新しい場所へ移します。量が多いと時間がかかります。", [$"今：{_hub.Store.WorkDir}", $"新しい場所：{dir}"], "移す"))
                return;
            var changed = await _hub.CallAsync<WorkDirChanged>("set_work_dir", new { path = dir, moveImages = true });
            _shell.StatusText = changed.Left > 0
                ? $"生成した画像の置き場を変えました。移せなかった {changed.Left:N0} 件は、前の場所のまま使えます"
                : "生成した画像の置き場を変えました";
            _hub.RaiseResults();
        })));
        Folder(rows, "モデルの退避先", "model_archive_dir", "未設定", "「モデル」でOFFにしたモデルを移しておく場所です（HDDなど）。", _hub.Models.CheckArchive);
        Switch(rows, "モデルをベースモデルごとのフォルダーに分ける", "models_by_base", true, "ダウンロードしたとき、loras\\Illustrious のように置きます");
        Fold(rows);
        var host = new StackPanel();
        double? days = _hub.Ui<double?>("rejectedDays") ?? 7;
        _parts.Number(host, "除外した画像を残す日数", 1, 365, () => days, v => _hub.SaveUi("rejectedDays", days = Math.Round(v!.Value)), width: 90);
        Row(rows, "除外した画像を残す日数", "「生成結果」の「片付ける」で、これより古いものをごみ箱へ移します", host);

        static string Stamp() => DateTime.Now.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture);
        Row(rows, "バックアップ", "自動では取りません", Buttons(
            Ask("記録と設定だけ", "作っています…", () => BackupAsync(false, Stamp())), Ask("画像・動画も", "作っています…", () => BackupAsync(true, Stamp()))));
        Button restore = null!;
        restore = Ask("選んで戻す", "調べています…", async () =>
        {
            var entries = await _hub.CallAsync<BackupEntry[]>("backup_list");
            var menu = CreatePages.Menu(restore);
            foreach (var e in entries.Take(20))
                CreatePages.Add(menu, Path.GetFileName(Path.TrimEndingDirectorySeparator(e.Dir)), () => _ = RestoreAsync(e.Dir, Stamp()));
            if (entries.Length == 0)
                _shell.StatusText = "バックアップがまだありません";
            else
                menu.IsOpen = true;
        });
        Row(rows, "バックアップから戻す", "今の記録は、戻す前に控えを取ります", restore);
        Folder(rows, "バックアップの置き場", "backup_dir", "空なら、KsanHubのバックアップの保存先", "");
        Fold(rows);
    }

    private async Task BackupAsync(bool everything, string stamp)
    {
        var made = await _hub.CallAsync<BackupEntry>("backup_create", new { includeImages = everything, includeVideos = everything, stamp });
        _shell.StatusText = "バックアップを作りました: " + made.Dir;
    }

    private async Task RestoreAsync(string dir, string stamp)
    {
        if (!_shell.ConfirmCreate("バックアップから戻しますか？", "生成の記録と設定を、このバックアップの時点に戻します。", [dir], "戻す"))
            return;
        _shell.StatusText = await _hub.TryAsync(async () =>
        {
            await _hub.CallAsync("backup_restore", new { dir, stamp });
            await _hub.RepairPathsAsync();
        }) is { } error ? "戻せませんでした: " + error : "バックアップから戻しました。設定の画面を開き直すと、戻した値が出ます";
        if (await _hub.TryAsync(_hub.PrepareDatabaseAsync) is { } broken)
            _shell.StatusText = "生成の記録を開けませんでした: " + broken;
    }

    private void Heat()
    {
        var rows = Group("GPUの温度", "熱くなりすぎる前に、生成を一時停止します", "しきい値 冷却 停止 熱", detail: true);
        var fields = new List<SettingsRow>();
        var own = new SettingsSwitch { Content = "止める温度を自分で決める", Note = "切ると、GPUの仕様から自動で決めます", IsChecked = _hub.Setting<JsonObject?>("thermal", null) is not null };
        rows.Children.Add(own);
        own.Click += (_, _) =>
        {
            Save("thermal", own.IsChecked == true ? EngineDefaults.Of("thermal") : null);
            Show();
        };
        foreach (var (name, key, fallback, note) in new[]
        {
            ("注意の色にする温度（°C）", "thermal.warn_c", 83, ""), ("一時停止する温度（°C）", "thermal.pause_c", 87, ""),
            ("再開する温度（°C）", "thermal.resume_c", 75, "一時停止のあと、ここまで冷めたら続けます"), ("緊急停止する温度（°C）", "thermal.emergency_c", 92, "すぐに生成を止めます"),
        })
        {
            Number(rows, name, key, fallback, 40, 110, note);
            fields.Add((SettingsRow)rows.Children[^1]);
        }
        Number(rows, "温度を読めないときに続ける分", "blind_work_minutes", 30, 1, 600);
        Number(rows, "温度を読めないときに休む分", "blind_rest_minutes", 5, 0, 120, "0なら休みません");
        Show();

        void Show()
        {
            foreach (var f in fields)
                f.IsEnabled = own.IsChecked == true;
        }
    }

    private void Sites()
    {
        var rows = Group("モデルを配るサイト", "ログインが必要なモデルをダウンロードするときに使います", "Civitai Hugging Face トークン APIキー");
        Token(rows, "Civitai", "civitai");
        Token(rows, "Hugging Face", "hf");
        Switch(rows, "参考画像を保存したら、Civitaiでも「いいね」を付ける", "civitai_sync.like_images", false);
        Collection(rows, "参考画像を保存したら入れるCivitaiのコレクション", "civitai_sync.image_collection", "Image");
        Collection(rows, "モデルをダウンロードしたら入れるCivitaiのコレクション", "civitai_sync.model_collection", "Model");
    }

    private sealed record TrainSummary(int Fired, int Cracked, double HoldoutAccuracy, int HoldoutSize);

    private sealed record CollectionRef(long Id, string Name);

    private sealed record CivitaiCollection(long Id, string Name, string Kind);

    private sealed record SyncTargets(CivitaiCollection[] Collections, bool? CanCollect);

    /// <summary>Civitai のコレクションを選ぶ行（自分のものだけ。非公開で新しく作ることもできる）。</summary>
    private void Collection(Panel to, string name, string key, string kind)
    {
        string Now() => _hub.Setting<CollectionRef?>(key, null) is { } c ? $"「{c.Name}」に入れます" : "入れません";
        SettingsRow row = null!;
        Button pick = null!;
        pick = Ask("選ぶ", "読んでいます…", async () =>
        {
            var targets = await _hub.CallAsync<SyncTargets>("civitai_sync_targets");
            if (targets.CanCollect == false)
            {
                _shell.StatusText = "今のトークンでは、コレクションに入れられません。Civitaiのアカウントの設定で、書き込みのできるトークンを作ってください";
                return;
            }
            var menu = CreatePages.Menu(pick);
            var now = _hub.Setting<CollectionRef?>(key, null)?.Id;
            CreatePages.Add(menu, "入れない", () => Set(null), now is null);
            foreach (var c in targets.Collections.Where(c => c.Kind == kind || c.Kind.Length == 0))
                CreatePages.Add(menu, c.Name, () => Set(new(c.Id, c.Name)), c.Id == now);
            menu.Items.Add(new Separator());
            CreatePages.Add(menu, "新しく作る（非公開）…", () => _ = MakeAsync());
            menu.IsOpen = true;
        });
        row = Row(to, name, Now(), pick);

        void Set(CollectionRef? c)
        {
            Save(key, c is null ? null : new JsonObject { ["id"] = c.Id, ["name"] = c.Name });
            row.Note = Now();
        }

        async Task MakeAsync()
        {
            if (_shell.PromptCreate("Civitaiに新しいコレクションを作る", "自分だけに見えるコレクションを作ります。", "", "作る", t => t.Trim().Length is 0 or > 30 ? "名前は1〜30文字で入れてください" : null) is not { } text)
                return;
            if (await _hub.TryAsync(async () =>
            {
                var made = await _hub.CallAsync<CivitaiCollection>("civitai_create_collection", new { name = text.Trim(), kind });
                Set(new(made.Id, made.Name));
            }) is { } error)
                _shell.StatusText = error;
        }
    }

    private void Token(Panel to, string name, string command) => Row(to, name + "のトークン", "Windowsの資格情報マネージャーに保存します", Buttons(
        Ask("登録する", "登録しています…", async () =>
        {
            if (_shell.PromptCreate(name + "のトークン", "サイトのアカウントの設定で作ったトークンを貼り付けてください。", "", "登録する", t => t.Trim().Length == 0 ? "トークンを入れてください" : null) is not { } token)
                return;
            await _hub.CallAsync(command + "_set_token", new { token = token.Trim() });
            _shell.StatusText = name + "のトークンを登録しました";
        }),
        Ask("消す", "消しています…", async () =>
        {
            if (!await _hub.CallAsync<bool>(command + "_has_token"))
            {
                _shell.StatusText = name + "のトークンは登録されていません";
                return;
            }
            await _hub.CallAsync(command + "_clear_token");
            _shell.StatusText = name + "のトークンを消しました";
        })));
}
