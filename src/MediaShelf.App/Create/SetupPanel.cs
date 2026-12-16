using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using MediaShelf.App.ViewModels;
using MediaShelf.Creating;

namespace MediaShelf.App.Create;

/// <summary>
/// 「生成」を初めて開いたときの準備の画面。この PC で使えるかを見てから、生成エンジン・ComfyUI・ローカル LLM を入れる。
/// 勝手には何もダウンロードしない。
/// </summary>
internal sealed class SetupPanel : ScrollViewer
{
    private sealed record ToolStatus(string? Installed, bool Installing, bool Nvidia);

    private sealed record ToolLatest(string Version, long Bytes);

    private sealed record ToolInstalled(string Dir, bool Cpu, string Version);

    private sealed record ToolProgress(string Stage, long Done, long Total);

    private readonly ShellViewModel _shell;
    private readonly CreateHub _hub;
    private readonly FormParts _parts;
    private readonly StackPanel _left = new(), _steps = new();
    private readonly TextBlock _title, _detail, _facts;
    private readonly TextBlock _working;
    private readonly ProgressBar _bar;
    private CancellationTokenSource? _job;

    public SetupPanel(FrameworkElement owner, ShellViewModel shell, CreateHub hub)
    {
        (_shell, _hub, _parts) = (shell, hub, new FormParts(owner, () => { }));
        (VerticalScrollBarVisibility, Focusable) = (ScrollBarVisibility.Auto, false);
        var page = new Grid { Margin = new Thickness(18, 6, 18, 24), MaxWidth = 1180 };
        page.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(3, GridUnitType.Star) });
        page.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(16) });
        page.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(2, GridUnitType.Star) });
        Content = page;
        page.Children.Add(_left);

        _parts.Text(_left, "Section", "「作る」を使う準備", bottom: 10).FontSize = 20;
        var pc = Card(_left);
        _title = _parts.Text(pc, "Section");
        _detail = _parts.Text(pc, "Sub", top: 4);
        _facts = _parts.Text(pc, "Sub", top: 8);
        _working = _parts.Text(_left, "Sub", bottom: 8);
        _bar = new ProgressBar { Style = _parts.Style("ThinProgressBar"), Height = 6, Margin = new Thickness(0, 0, 0, 14), Visibility = Visibility.Collapsed, Maximum = 100 };
        _left.Children.Add(_bar);
        _left.Children.Add(_steps);

        var right = new StackPanel();
        Grid.SetColumn(right, 2);
        page.Children.Add(right);
        var others = Card(right);
        _parts.Text(others, "Section", "GPUごとの目安", bottom: 4);
        foreach (var (name, when, what) in new[]
        {
            ("使えます", "NVIDIAでVRAM 12GB以上", "画像も動画も生成できます。"), ("画像は使えます", "NVIDIAでVRAM 8GB以上12GB未満", "動画（img2vid）は難しい可能性があります。"),
            ("おすすめしません", "VRAM 8GB未満、またはNVIDIA以外", "生成できない、またはとても遅い可能性があります。"), ("使えません", "専用のGPUがない（内蔵GPUだけ）", "生成はできません。ほかの画面はそのまま使えます。"),
        })
        {
            var line = _parts.Text(others, "Sub", $"{name}：{when}", 10);
            (line.Foreground, line.FontWeight) = ((Brush)owner.FindResource("TextBrush"), FontWeights.SemiBold);
            _parts.Text(others, "Sub", what, 2);
        }
        _parts.Text(others, "Sub", "「見る」「集める」「ツール」の画面は、生成エンジンがなくてもそのまま使えます。", 16);
        hub.EngineEvent += OnEvent;
    }

    public void Close()
    {
        _hub.EngineEvent -= OnEvent;
        _job?.Cancel();
    }

    /// <summary>準備が終わった（生成の画面に切り替える）。</summary>
    public event Action? Done;

    /// <summary>準備の画面が要るか（生成エンジンがない・生成の記録を使えない・ComfyUI の場所が決まっていない）。</summary>
    public static bool IsNeeded(CreateHub hub) => !hub.HasEngine || hub.Engine.State == EngineState.Incompatible || !hub.IsReady || hub.Setting("comfy_dir", "").Length == 0;

    private StackPanel Card(Panel to)
    {
        var body = new StackPanel();
        to.Children.Add(new Border { Style = _parts.Style("Card"), Margin = new Thickness(0, 0, 0, 14), Child = body });
        return body;
    }

    internal GpuCheck? Judged { get; set; }

    public async Task ShowAsync()
    {
        Judged ??= await Task.Run(Gpu.Check);
        (_title.Text, _detail.Text) = ("このPC：" + Judged.Title, Judged.Detail);
        var free = FreeBytes();
        _facts.Text = string.Join("\n", new[]
        {
            Judged.Adapter is { } a ? $"GPU：{a.Name}（VRAM {Math.Round((Judged.Reading?.VramTotal ?? a.DedicatedBytes) / (double)(1L << 30))}GB）" : "GPU：専用のGPUがありません",
            Judged.Reading is { } r ? $"ドライバー：{r.Driver}" : "", free is { } f ? $"ディスクの空き：{Sizes.Text(f)}（ComfyUIに約10GB、モデル1つに2〜7GBほど使います）" : "",
        }.Where(t => t.Length > 0));
        ShowSteps();
    }

    private static long? FreeBytes()
    {
        try { return new DriveInfo(Path.GetPathRoot(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData))!).AvailableFreeSpace; }
        catch (IOException) { return null; }
    }

    private void ShowSteps()
    {
        _steps.Children.Clear();
        var busy = _job is not null;
        Button Add(Panel to, string text, Action act, bool primary = false)
        {
            var b = _parts.Button(text, act, primary ? "PrimaryButton" : "SmallButton");
            (b.IsEnabled, b.Margin) = (!busy, new Thickness(0, 10, 8, 0));
            to.Children.Add(b);
            return b;
        }

        // 1 生成エンジン
        var engine = Card(_steps);
        var has = _hub.HasEngine && _hub.Engine.State != EngineState.Incompatible;
        _parts.Text(engine, "Section", "1　生成エンジン" + (has ? "：入っています" : ""));
        if (has)
        {
            if (_hub.DbState == KilnDbState.Newer)
                _parts.Text(engine, "Warn", "生成の記録が、このMediaShelfより新しい形です。MediaShelfを更新してください。", 6);
            else if (!_hub.IsReady)
                Add(_parts.Row(engine), "生成の記録を用意する", () => _ = WorkAsync("生成の記録を用意しています", _ => _hub.PrepareDatabaseAsync()), primary: true);
        }
        else
        {
            var package = _hub.Installer.Package;
            _parts.Text(engine, "Sub", package is null ? "このMediaShelfに合う生成エンジンは、まだ配布されていません。新しい版のMediaShelfで追加できるようになります。"
                : $"画像・動画の生成を受け持つプログラムです（{Sizes.Text(package.Bytes)}）。生成するときだけ起動し、しばらく使わないと自動で止まります。", 6);
            if (package is not null && Judged?.Verdict != GpuVerdict.None)
            {
                var row = _parts.Row(engine);
                if (package.Release.Length > 0)
                    Add(row, Judged?.Verdict == GpuVerdict.Risky ? "それでも生成エンジンを追加する" : "生成エンジンを追加する", () => _ = InstallEngineAsync(null), primary: true);
                Add(row, "手元のzipから入れる", () =>
                {
                    var dialog = new Microsoft.Win32.OpenFileDialog { Filter = "生成エンジンの配布物|*.zip", Title = "生成エンジンの配布物を選ぶ" };
                    if (dialog.ShowDialog() == true)
                        _ = InstallEngineAsync(dialog.FileName);
                }, primary: package.Release.Length == 0);
            }
        }

        // 2 ComfyUI
        var comfy = Card(_steps);
        var dir = _hub.Setting("comfy_dir", "");
        _parts.Text(comfy, "Section", "2　ComfyUI" + (dir.Length > 0 ? "：決まっています" : ""));
        _parts.Text(comfy, "Sub", dir.Length > 0 ? dir : "生成の中身を動かすプログラムです。生成エンジンが必要なときに裏で起動します。", 6);
        if (has && _hub.IsReady && dir.Length == 0)
        {
            var row = _parts.Row(comfy);
            Add(row, "いっしょに入れる（おすすめ）", () => _ = InstallComfyAsync(), primary: true);
            Add(row, "今あるComfyUIを使う", PickComfy);
        }

        // 3 ローカル LLM
        var llm = Card(_steps);
        _parts.Text(llm, "Section", "3　ローカルLLM（なくても使えます）" + (_hub.HasLlm ? "：決まっています" : ""));
        _parts.Text(llm, "Sub", "日本語の文からプロンプトを考えたり、言葉で直したりするのに使います。プロンプトを英語で書けば、なくても生成できます。", 6);
        if (has && _hub.IsReady && !_hub.HasLlm)
        {
            var row = _parts.Row(llm);
            Add(row, "Ollamaを入れる", () => _ = InstallOllamaAsync());
            Add(row, "使うモデルを設定で選ぶ", _shell.OpenCreateSettings);
        }
        if (busy)
            _steps.Children.Insert(0, _parts.Button("やめる", () => _job?.Cancel()));
        else if (!IsNeeded(_hub))
            _steps.Children.Insert(0, _parts.Button("生成を始める", () => Done?.Invoke(), "PrimaryButton"));
        if (_steps.Children[0] is Button first)
            (first.HorizontalAlignment, first.Margin) = (HorizontalAlignment.Left, new Thickness(0, 0, 0, 14));
    }

    private async Task WorkAsync(string text, Func<CancellationToken, Task> work)
    {
        if (_job is not null)
            return;
        _job = new CancellationTokenSource();
        Step(new InstallStep(text, null));
        ShowSteps();
        string? error = null;
        try { await work(_job.Token); }
        catch (OperationCanceledException) { error = "やめました"; }
        catch (Exception e) when (e is EngineException or IOException or UnauthorizedAccessException or Microsoft.Data.Sqlite.SqliteException) { error = e.Message; }
        _job.Dispose();
        _job = null;
        (_working.Text, _bar.Visibility) = (error ?? "", Visibility.Collapsed);
        ShowSteps();
    }

    private void Step(InstallStep step)
    {
        (_working.Text, _bar.Visibility) = (step.Text + "…" + (step.Percent is { } p ? $"（{p:0}%）" : ""), Visibility.Visible);
        (_bar.IsIndeterminate, _bar.Value) = (step.Percent is null, step.Percent ?? 0);
    }

    private Task InstallEngineAsync(string? zip) => WorkAsync("生成エンジンを追加しています", async cancel =>
    {
        var progress = new Progress<InstallStep>(s =>
        {
            if (_job is not null)
                Step(s);
        });
        await _hub.InstallEngineAsync(zip, progress, cancel);
        await _hub.PrepareDatabaseAsync();
    });

    private Task InstallComfyAsync() => WorkAsync("ComfyUIの配布元を確かめています", async cancel =>
    {
        using var stop = cancel.Register(() => _ = _hub.TryAsync(() => _hub.CallAsync("comfy_setup_cancel")));
        var status = await _hub.CallAsync<ToolStatus>("comfy_setup_status", cancel: cancel);
        if (status.Installed is { Length: > 0 } ready)
        {
            SetComfy(ready);
            return;
        }
        var made = await _hub.CallAsync<ToolInstalled>("comfy_setup_install", cancel: cancel);
        SetComfy(made.Dir);
    });

    private void SetComfy(string dir)
    {
        if (_hub.SetSetting("comfy_dir", dir) is { } error)
            throw new EngineException(error);
    }

    private void PickComfy()
    {
        if (_shell.PickCreateFolder("ComfyUIのフォルダーを選ぶ（main.py か run_nvidia_gpu.bat のある場所）") is not { } dir)
            return;
        if (!File.Exists(Path.Combine(dir, "main.py")) && !File.Exists(Path.Combine(dir, "ComfyUI", "main.py")))
        {
            _working.Text = "選んだフォルダーに ComfyUI（main.py）が見つかりません。";
            return;
        }
        _working.Text = _hub.SetSetting("comfy_dir", dir) is { } error ? error : "";
        ShowSteps();
    }

    private Task InstallOllamaAsync() => WorkAsync("Ollamaの配布元を確かめています", async cancel =>
    {
        using var stop = cancel.Register(() => _ = _hub.TryAsync(() => _hub.CallAsync("ollama_setup_cancel")));
        await _hub.CallAsync("ollama_setup_install", cancel: cancel);
        _shell.StatusText = "Ollamaを入れました。設定の「作る」で、使うモデルを選んでください";
    });

    private void OnEvent(string name, JsonElement data)
    {
        if (name is not ("comfy-setup" or "ollama-setup") || _job is null)
            return;
        try
        {
            if (data.Deserialize<ToolProgress>(EngineProtocol.Json) is { } p)
                Step(p.Stage switch
                {
                    "download" => new InstallStep("ダウンロードしています", p.Total > 0 ? p.Done * 100.0 / p.Total : null),
                    "verify" => new InstallStep("配布元の情報と照らし合わせています", null),
                    _ => new InstallStep("入れています（数分かかることがあります）", null),
                });
        }
        catch (JsonException) { }
    }
}
