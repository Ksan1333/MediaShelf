using System.Globalization;
using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using MediaShelf.App.ViewModels;
using MediaShelf.Collecting;
using MediaShelf.Creating;

namespace MediaShelf.App.Create;

/// <summary>画像に埋め込まれた生成の設定（生成エンジンの image_summary）。</summary>
public sealed record ImageSummary(string? Positive, string? Negative, ulong? Seed, int? Steps, double? Cfg, string? Sampler, string? Checkpoint, int? Width, int? Height, LoraSpec[]? Loras);

/// <summary>生成結果の右の欄。</summary>
public partial class ResultDetail : UserControl
{
    private static readonly string[] BadMarks = ["キャラが似ていない", "破綻（手・顔・体）", "絵柄が合わない", "構図・ポーズがいまいち", "画質が粗い"];
    private static readonly string[] GoodMarks = ["キャラが似ている", "手・顔・体がきれい", "絵柄が好み", "構図・ポーズが良い", "画質がきれい"];

    private readonly ShellViewModel _shell;
    private readonly CreateHub _hub;
    private readonly ResultsPage _page;
    private IReadOnlyList<ResultItem> _items = [];

    public ResultDetail(ShellViewModel shell, CreateHub hub, ResultsPage page)
    {
        InitializeComponent();
        (_shell, _hub, _page) = (shell, hub, page);
    }

    private ResultItem? One => _items is [var one] ? one : null;

    private List<ResultItem> Images => [.. _items.Where(i => i.Image is not null)];

    public void Show(IReadOnlyList<ResultItem> items)
    {
        _items = items;
        Nothing.Visibility = Shown(items.Count == 0);
        Body.Visibility = Shown(items.Count > 0);
        if (items.Count == 0)
            return;
        var one = One;
        Single.Visibility = Shown(one is not null);
        ShowPicture(one);
        Heading.Text = one?.Title ?? $"{items.Count:N0} 件を選択中";
        Facts.Text = one is null ? "" : $"{one.Width} × {one.Height}・{CreatePages.When(one.At)}" + (one.Image?.Upscaled is null ? "" : "・拡大後あり");
        Reasons.Text = (one?.Image?.Reasons ?? one?.Clip?.Reasons) is { Length: > 0 } why && one?.Image?.Adopted != true ? string.Join("・", why) : "";

        ShowStars();
        var marks = one?.Image?.Marks ?? [];
        Marks.Visibility = Shown(one?.Image is not null);
        Marks.Content = marks.Length == 0 ? "★の理由を付ける" : string.Join("・", marks);

        var movable = items.Where(i => i.Ref is null && !i.InLibrary).ToList();
        Add.Visibility = Shown(items.Any(i => i.Ref is null));
        Add.IsEnabled = movable.Count > 0;
        Add.Content = items.Count == 1 ? "ライブラリに入れる" : $"{movable.Count:N0} 件をライブラリに入れる";
        AddNote.Text = items.All(i => i.Ref is not null) ? "" : movable.Count == 0 ? "ライブラリに入っています。" : "";

        if (one is not null)
            ShowOne(one);
        ShowButtons();
    }

    // ---- 絵（2027-01-02 ユーザー「クリックしたときに出る右のサイドバーに画像を出してほしい」） ----

    private const double PictureMaxHeight = 400;

    private ResultItem? _pictured;

    /// <summary>絵を読み終えるまで（テスト・見本の絵）。</summary>
    internal Task PictureLoading { get; private set; } = Task.CompletedTask;

    private void ShowPicture(ResultItem? item)
    {
        PictureHost.Visibility = Shown(item is not null);
        if (item is null)
        {
            (_pictured, PictureButton.Background) = (null, null);
            return;
        }
        var same = ReferenceEquals(item, _pictured);
        _pictured = item;
        PlayMark.Visibility = Shown(item.IsVideo);
        SizePicture();
        if (!same)
            PictureLoading = LoadPictureAsync(item);
    }

    /// <summary>一覧の小さい絵をすぐ出し、画像なら、欄の大きさに合わせて読み直したものに替える。</summary>
    private async Task LoadPictureAsync(ResultItem item)
    {
        void Put(ImageSource? picture)
        {
            if (ReferenceEquals(item, _pictured) && picture is not null)
                PictureButton.Background = new ImageBrush(picture) { Stretch = Stretch.UniformToFill };
        }

        PictureButton.Background = null;
        Put(item.Picture ?? await _page.PictureAsync(item));
        if (!item.IsVideo && ReferenceEquals(item, _pictured))
            Put(await Task.Run(() => Collect.SitePicture.Load(item.Shown, 720)));
    }

    private void OnPictureHostSize(object sender, SizeChangedEventArgs e)
    {
        if (e.WidthChanged)
            SizePicture();
    }

    /// <summary>絵の縦横の比で大きさを決める（読み終わる前に決めるので、下の項目が動かない）。</summary>
    private void SizePicture()
    {
        if (_pictured is not { } item || PictureHost.ActualWidth <= 0)
            return;
        var width = Math.Min(PictureHost.ActualWidth, PictureMaxHeight * item.Ratio);
        (PictureButton.Width, PictureButton.Height) = (width, width / item.Ratio);
    }

    private void OnPicture(object sender, RoutedEventArgs e)
    {
        if (_pictured is { } item)
            _page.Open(item);
    }

    private static Visibility Shown(bool on) => on ? Visibility.Visible : Visibility.Collapsed;

    private void ShowStars()
    {
        Stars.Children.Clear();
        var refs = _items.All(i => i.Ref is not null);
        var now = _items.Select(i => i.Rating).Distinct().ToList() is [var same] ? same : 0;
        var max = refs ? 1 : _items.Any(i => i.Clip is not null) ? 5 : KilnImage.God;
        for (var n = 1; n <= max; n++)
        {
            var rating = n;
            var star = new Button
            {
                Style = (Style)FindResource("GhostButton"), Padding = new Thickness(3, 2, 3, 2), FontFamily = (FontFamily)FindResource("IconFont"), FontSize = 18,
                Content = refs ? n <= now ? "" : "" : n <= now ? "" : "",
                Foreground = (Brush)FindResource(n <= now ? "FavoriteBrush" : "MutedBrush"),
                ToolTip = refs ? "お気に入り" : n == KilnImage.God ? "★6（いちばん良いもの）" : $"★{n}（キーの{n}でも付けられます）",
            };
            System.Windows.Automation.AutomationProperties.SetName(star, refs ? "お気に入り" : $"★{n}");
            star.Click += (_, _) => _page.SetRating(_items, rating == now ? 0 : rating);
            Stars.Children.Add(star);
        }
    }

    private void ShowOne(ResultItem item)
    {
        Table.Children.Clear();
        Table.RowDefinitions.Clear();
        void Row(string label, string value, bool copy)
        {
            var row = Table.RowDefinitions.Count;
            Table.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            var head = new TextBlock { Text = label, FontSize = 13, Margin = new Thickness(0, 0, 8, 6), Foreground = (Brush)FindResource("SubtleTextBrush") };
            FrameworkElement body = new TextBlock { Text = value, FontSize = 13, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 6) };
            if (copy)
            {
                body.Cursor = Cursors.Hand;
                body.ToolTip = "押すとコピーします";
                body.MouseLeftButtonUp += (_, _) => Copied(value, label);
            }
            Grid.SetRow(head, row);
            Grid.SetRow(body, row);
            Grid.SetColumn(body, 1);
            Table.Children.Add(head);
            Table.Children.Add(body);
        }

        foreach (var (label, value, copy) in ResultFacts.Settings(item))
            Row(label, value, copy);
        PromptLabel.Text = ResultFacts.PromptLabel(item);
        Prompt.Text = item.Prompt.Length > 0 ? item.Prompt : "（書かれていません）";
        CopyPrompt.IsEnabled = item.Prompt.Length > 0;
        KeepPrompt.IsEnabled = item.Prompt.Length > 0 && item.Clip is null;
        Negative.Text = ResultFacts.Negative(item);
        NegativeFold.Visibility = Shown(Negative.Text.Length > 0);
        ReviewText.Text = ReviewOf(item.Image?.Review);
        ReviewBox.Visibility = Shown(ReviewText.Text.Length > 0);
    }

    private static string ReviewOf(JsonElement? review)
    {
        if (review is not { ValueKind: JsonValueKind.Object } r)
            return "";
        var lines = new List<string>();
        if (r.TryGetProperty("score", out var score))
            lines.Add($"LLMの見立て：{score.GetRawText()} 点");
        if (r.TryGetProperty("note", out var note) && note.GetString() is { Length: > 0 } text)
            lines.Add(text);
        if (r.TryGetProperty("issues", out var issues) && issues.ValueKind == JsonValueKind.Array)
            lines.AddRange(issues.EnumerateArray().Select(i => "・" + i.GetString()));
        return string.Join("\n", lines);
    }

    private void ShowButtons()
    {
        Again.Children.Clear();
        Others.Children.Clear();
        void Button(WrapPanel to, string text, string tip, Action act, bool enabled = true)
        {
            var button = new Button { Style = (Style)FindResource("SmallButton"), Content = text, ToolTip = tip, IsEnabled = enabled };
            button.Click += (_, _) => act();
            to.Children.Add(button);
        }

        var images = Images;
        var engine = _hub.HasEngine;
        if (images.Count > 0)
        {
            Button(Again, "同じ設定で再生成", "同じシードでもう一度生成します（予約に入れます）", () => _ = AgainAsync("same"), engine);
            Button(Again, "シードだけ変える", "設定はそのままで、別の絵にします（予約に入れます）", () => _ = AgainAsync("seed"), engine);
        }
        if (One is { } one)
        {
            if (one.Clip is null)
            {
                Button(Again, "設定を「生成」に入れる", "プロンプトと設定を生成の画面に入れて、直してから生成します", () => UseSettings(one));
                if (!one.IsVideo)
                {
                    Button(Again, "この画像でimg2img", "この画像をもとにして描き直します", () => UseAsImage(one, "img2img"));
                    Button(Again, "動画にする", "この画像から短い動画を作ります", () => UseAsImage(one, "img2vid"));
                }
            }
            else
            {
                Button(Again, "続きを作る", "最後のコマから続きの動画を作って、つなぎます", () => _ = ClipAgainAsync(one.Clip!.Id, "rokuro_continue", new { id = one.Clip!.Id, motion = (string?)null, now = false }), engine);
                Button(Again, "シードを変えて作り直す", "同じ画像と動きで、もう一度作ります", () => _ = ClipAgainAsync(one.Clip!.Id, "rokuro_rethrow", new { id = one.Clip!.Id, now = false }), engine);
            }
        }
        AgainLabel.Visibility = Shown(Again.Children.Count > 0);
        WordsPart.Visibility = Shown(images.Count > 0);
        WordsGo.IsEnabled = engine && _hub.HasLlm;
        WordsGo.ToolTip = !engine ? "生成エンジンが必要です" : !_hub.HasLlm ? "設定の「作る」でローカルLLMを選ぶと使えます" : "プロンプトを注文に合わせて直し、予約に入れます";
        ToolTipService.SetShowOnDisabled(WordsGo, true);

        if (images.Count > 0)
        {
            Button(Others, "アップスケール", "生成の合間に1枚ずつ大きくします", () => _ = UpscaleAsync(), engine);
            Button(Others, "書き出す", "設定の「作る」で決めた形式と大きさで書き出します", () => _ = ExportAsync(), engine);
            if (One is { Image: { } image })
                Button(Others, "画像を見てもらう", "画像を見るLLMに、注文どおりか・おかしい所はないかを見てもらいます", () => _ = ReviewAsync(image.Id), engine && _hub.Setting("vision_model", "").Length > 0);
            if (One is { Image: { } same })
                Button(Others, "同じ設定の参考画像", "モデル・LoRA・プロンプトが近い参考画像を、近い順に開きます", () => _ = OpenSameRefsAsync(same.Id), engine);
            var adopted = images.All(i => i.Image!.Adopted);
            Button(Others, adopted ? "除外する" : "採用に戻す", adopted ? "採用から外します（日数がたつと片付けの対象になります）" : "採用にします", () => _page.SetAdopted(images, !adopted));
        }
        if (_items.Where(i => i.Clip is not null).ToList() is { Count: > 0 } clips)
        {
            var adopted = clips.All(i => i.Clip!.Adopted);
            Button(Others, adopted ? "採用をやめる" : "採用にする", "採用した動画は、片付けの対象になりません", () => _page.SetAdopted(clips, !adopted));
        }
        if (One is { Ref: { PageUrl.Length: > 0 } reference })
            Button(Others, "元のページを開く", reference.PageUrl, () => CreatePages.OpenUrl(reference.PageUrl));
        if (One is { } single)
            Button(Others, "場所を開く", "入っているフォルダーを、新しいタブで開きます", () => _shell.ShowPlaceOf(single.Shown));
        Button(Others, "ごみ箱に入れる", "ファイルをごみ箱に入れます（Delete）", () => _ = _page.DeleteAsync(_items));
    }

    // ---- 生成の画面へ ----

    /// <summary>画像の設定を生成の画面に入れる。LoRA の強さは画像に埋め込まれた設定から読む（生成エンジンがなければ 1.0 にする）。</summary>
    internal async void UseSettings(ResultItem item)
    {
        if (item.Ref is { } r)
        {
            _shell.OpenGenerate(Presets.Of(r, await MineAsync()));
            return;
        }
        if (item.Image is not { } i)
            return;
        _shell.OpenGenerate(Presets.Of(i, await SummaryAsync(i)));
    }

    /// <summary>この絵のプロンプトを、名前を付けて保存する。ベースモデルは、使ったモデルに合わせる。</summary>
    internal async Task KeepPromptAsync(ResultItem item)
    {
        var baseModel = item.Ref is { } r ? CreatePages.GuessBase(r.BaseModel)
            : CreatePages.BaseFor((await MineAsync()).FirstOrDefault(m => m.Kind == "Checkpoint" && item.Image?.Checkpoint is { } used && FormParts.SameName(m.Name, used)),
                (_hub.Ui<GenerateState>("generate") ?? new GenerateState()).BaseModel);
        PromptSaving.Ask(_shell, _hub, PromptSaving.Of(item, baseModel));
    }

    /// <summary>手持ちのモデル。読めなければ空（手持ちにないものとして入れる）。</summary>
    private Task<List<LocalModel>> MineAsync() => Task.Run<List<LocalModel>>(() =>
    {
        try { return _hub.Models.List(); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or Microsoft.Data.Sqlite.SqliteException or KilnSettingsBrokenException) { return []; }
    });

    private async Task<ImageSummary?> SummaryAsync(KilnImage image)
    {
        if (!_hub.HasEngine)
            return null;
        try { return await _hub.CallAsync<ImageSummary>("image_summary", new { id = image.Id }); }
        catch (EngineException) { return null; }
    }

    internal async void UseAsImage(ResultItem item, string mode)
    {
        if (mode == "img2vid")
        {
            _shell.OpenGenerate(new GeneratePreset { Label = "生成結果の画像", Mode = mode, InitImage = item.Shown, SourceImageId = item.Image?.Id, Motion = "" });
            return;
        }
        var preset = item.Image is { } i ? Presets.Of(i, await SummaryAsync(i)) : Presets.Of(item.Ref!, await MineAsync());
        _shell.OpenGenerate(preset with { Label = "選んだ画像（img2img）", Mode = mode, InitImage = item.Shown, InitDenoise = item.Image?.Upscaled is null ? 0.6 : 0.35, Seed = null, Size = null });
    }

    // ---- 生成エンジンに頼むこと ----

    private async Task AskAsync(string doing, Func<Task<string>> work)
    {
        IsEnabled = false;
        _shell.StatusText = doing;
        try { _shell.StatusText = await work(); }
        catch (Exception e) when (e is EngineException or IOException or UnauthorizedAccessException or Microsoft.Data.Sqlite.SqliteException or KilnSettingsBrokenException) { _shell.StatusText = e.Message; }
        finally { IsEnabled = true; }
    }

    private static RerunItem[] Labels(IEnumerable<ResultItem> images) =>
        [.. images.Select(i => new RerunItem(i.Image!.Id, i.Prompt.Length > 40 ? i.Prompt.Cut(40) + "…" : i.Prompt))];

    private static string Queued(RerunResult r) =>
        $"{r.Queued:N0} 件を予約に入れました" + (r.Paused ? "（予約は一時停止しています）" : "") + (r.Failed.Length > 0 ? $"。入れられなかったもの {r.Failed.Length:N0} 件: {r.Failed[0]}" : "");

    private Task AgainAsync(string mode) => AskAsync("予約に入れています…", async () =>
    {
        var result = await _hub.CallAsync<RerunResult>("enqueue_from_images", new { items = Labels(Images), mode });
        _hub.RefreshQueue();
        return Queued(result);
    });

    private Task ClipAgainAsync(long id, string command, object args) => AskAsync("予約に入れています…", async () =>
    {
        await _hub.CallAsync(command, args);
        _hub.RefreshQueue();
        return "動画を予約に入れました";
    });

    private void OnWordsKey(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter && WordsGo.IsEnabled)
        {
            e.Handled = true;
            OnWords(sender, e);
        }
    }

    private void OnWords(object sender, RoutedEventArgs e)
    {
        var instruction = Words.Text.Trim();
        if (instruction.Length == 0)
        {
            Words.Focus();
            return;
        }
        var keepSeed = KeepSeed.IsChecked == true;
        _ = AskAsync("プロンプトを直しています…", async () =>
        {
            var result = await _hub.CallAsync<RerunResult>("rerun_with_words", new { items = Labels(Images), instruction, keepSeed });
            Words.Text = "";
            _hub.RefreshQueue();
            return Queued(result);
        });
    }

    private Task UpscaleAsync() => AskAsync("アップスケールを頼んでいます…", async () =>
    {
        var ids = Images.ConvertAll(i => i.Image!.Id);
        await _hub.CallAsync("enqueue_upscale", new { ids });
        return $"{ids.Count:N0} 枚をアップスケールの順番に入れました";
    });

    private sealed record SameRef(string FilePath);

    /// <summary>同じモデル・LoRA・プロンプトに近い参考画像を、近い順にビューアで開く。</summary>
    internal Task OpenSameRefsAsync(long id) => AskAsync("同じ設定の参考画像を探しています…", async () =>
    {
        var near = await _hub.CallAsync<SameRef[]>("refs_like_image", new { imageId = id });
        var found = await Task.Run(() => near.Select(r => r.FilePath).Where(File.Exists).ToList());
        if (found.Count == 0)
            return "同じ設定の参考画像はありません";
        await _shell.OpenArrivalsAsync(found[0], found, "同じ設定の参考画像", showInfo: true);
        return $"同じ設定の参考画像を {found.Count:N0} 枚見つけました（近い順）";
    });

    private Task ExportAsync() => AskAsync("書き出しています…", async () =>
    {
        var result = await _hub.CallAsync<ExportResult>("export_images", new { ids = Images.ConvertAll(i => i.Image!.Id), options = (object?)null });
        return $"{result.Written.Length:N0} 枚を「{result.Dir}」に書き出しました" + (result.Failed.Length > 0 ? $"。書き出せなかったもの {result.Failed.Length:N0} 枚: {result.Failed[0]}" : "");
    });

    private Task ReviewAsync(long id) => AskAsync("画像を見てもらっています…", async () =>
    {
        await _hub.CallAsync("vision_review", new { id });
        _hub.RaiseResults();
        return "見立てを右の欄に出しました";
    });

    // ---- ここだけで済むこと ----

    private void OnAdd(object sender, RoutedEventArgs e) => _ = AddToLibraryAsync(_items);

    internal async Task AddToLibraryAsync(IReadOnlyList<ResultItem> items)
    {
        IsEnabled = false; // 二度押しで二重に入れない
        var (files, clips) = await Task.Run(() => (items.Where(i => i.Ref is null && !i.InLibrary).Select(i => new CreatedFile(i.Shown, i.Rating)).ToList(),
            items.Where(i => i.Clip is not null).Select(i => i.Shown).ToHashSet(StringComparer.OrdinalIgnoreCase)));
        if (files.Count == 0)
        {
            IsEnabled = true;
            return;
        }
        try
        {
            var (added, failed) = await _shell.AddCreatedToLibraryAsync(files, (from, to) =>
            {
                if (!(clips.Contains(from) ? _hub.Store.MoveClip(from, to) : _hub.Store.MoveImage(from, to)))
                    throw new IOException("生成の記録に、この画像がありません");
            });
            if (added > 0 || failed.Count > 0)
                _shell.StatusText = $"{added:N0} 件をライブラリの「{ShellViewModel.CreatedMediaName}」に入れました" + (failed.Count > 0 ? $"。入れられなかったもの {failed.Count:N0} 件: {failed[0]}" : "");
        }
        finally { IsEnabled = true; }
        _hub.RaiseResults();
    }

    private void OnKeepPrompt(object sender, RoutedEventArgs e)
    {
        if (One is { Clip: null } item)
            _ = KeepPromptAsync(item);
    }

    private void OnCopyPrompt(object sender, RoutedEventArgs e)
    {
        if (One is { } item)
            Copied(item.Prompt, "プロンプト");
    }

    private void Copied(string text, string what) => _shell.StatusText = CreatePages.Copy(text) ? $"{what}をコピーしました" : "コピーできませんでした（ほかのアプリがクリップボードを使っています）";

    private void OnMarks(object sender, RoutedEventArgs e)
    {
        if (One?.Image is not { } image)
            return;
        var menu = CreatePages.Menu(Marks);
        foreach (var (mark, bad) in BadMarks.Select(m => (m, true)).Concat(GoodMarks.Select(m => (m, false))))
        {
            if (mark == GoodMarks[0])
                menu.Items.Add(new Separator());
            CreatePages.Add(menu, mark, () => ToggleMark(image, mark, bad), image.Marks.Contains(mark));
        }
        menu.IsOpen = true;
    }

    /// <summary>★の理由を付ける・外す。悪い理由を付けたら★1 にする（★がない・★3 以上のとき。今までの Kiln と同じ）。</summary>
    internal void ToggleMark(KilnImage image, string mark, bool bad) => _page.Do(() =>
    {
        var adding = !image.Marks.Contains(mark);
        _hub.Store.SetMarks(image.Id, adding ? [.. image.Marks, mark] : image.Marks.Where(m => m != mark));
        if (adding && bad && image.Rating is 0 or >= 3)
            _hub.Store.SetRating(image.Id, 1);
    });
}
