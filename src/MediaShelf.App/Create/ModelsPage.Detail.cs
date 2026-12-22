using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using MediaShelf.Creating;
using Microsoft.Data.Sqlite;

namespace MediaShelf.App.Create;

/// <summary>
/// モデルの画面の右の詳細（2026-12-22 ユーザー「LoRAをモデルに移して」。前はプロンプトの画面の LoRA のタブ）。
/// LoRA はトリガー語・セットで入れる語・ジャンル、どれもそれで作った画像を並べる。プロンプトの画面は文字だけ、モデルの画面はファイルを扱う。
/// </summary>
public partial class ModelsPage
{
    private int _detailTurn;

    /// <summary>詳細の画像の読み込み（テスト・見本の画面）。</summary>
    internal Task DetailLoading { get; private set; } = Task.CompletedTask;

    /// <summary>その種類の最初の行を選ぶ（見本の画面・テスト）。</summary>
    internal void PickFirst(string kind) => List.SelectedItem = Rows.FirstOrDefault(r => r.Model?.Kind == kind);

    private void OnPick(object sender, SelectionChangedEventArgs e) => ShowDetail(List.SelectedItem as ModelRow);

    private void OnCloseDetail(object sender, RoutedEventArgs e) => List.SelectedItem = null;

    private void ShowDetail(ModelRow? row)
    {
        Detail.Children.Clear();
        _detailTurn++;
        if (row?.Model is not { } model)
        {
            DetailPane.Visibility = Visibility.Collapsed;
            return;
        }
        DetailPane.Visibility = Visibility.Visible;
        DetailScroll.ScrollToTop();
        Detail.Children.Add(new TextBlock { Style = (Style)FindResource("Section"), Text = row.Name, TextWrapping = TextWrapping.Wrap });
        Detail.Children.Add(new TextBlock
        {
            Style = (Style)FindResource("Sub"), Margin = new Thickness(0, 4, 0, 0), TextWrapping = TextWrapping.Wrap,
            Text = string.Join("・", new[] { model.Sidecar?.VersionName, model.BaseModel, Sizes.Text(model.Size), model.Archived ? "OFF（退避先）" : "ON" }.Where(t => !string.IsNullOrEmpty(t))),
        });
        var lora = model.Kind == "LORA";
        string[] triggers = model.Sidecar?.TrainedWords ?? [];
        if (lora)
            LoraFields(model, words => triggers = words);
        if (row.Count > 0)
            Detail.Children.Add(new TextBlock { Style = (Style)FindResource("Sub"), Margin = new Thickness(0, 14, 0, 0), Text = $"これまでに {row.Count:N0} 回・最後に使った日 {CreatePages.When(row.LastUsed)}" });

        var buttons = new WrapPanel { Margin = new Thickness(0, 14, 0, 0) };
        if (model.Kind is "Checkpoint" or "LORA")
        {
            var go = Button(lora ? "このLoRAを足して生成" : "このモデルで生成", "PrimaryButton", () => _shell.OpenGenerate(lora
                ? new GeneratePreset { Label = row.Name, AddLora = (model.Name, triggers) }
                : new GeneratePreset { Label = row.Name, Checkpoint = model.Name, BaseModel = CreatePages.BaseOf(model) }));
            go.IsEnabled = !model.Archived;
            if (model.Archived)
                go.ToolTip = "OFFのモデルは、ONにすると使えます";
            ToolTipService.SetShowOnDisabled(go, true);
            buttons.Children.Add(go);
        }
        if (model.Sidecar is { Url.Length: > 0 } sidecar)
            buttons.Children.Add(Button("配布元のページを開く", "SmallButton", () => CreatePages.OpenUrl(sidecar.Url)));
        Detail.Children.Add(buttons);

        if (model.Kind is "Checkpoint" or "LORA")
            DetailLoading = ShotsAsync(model);
    }

    /// <summary>LoRA の欄：トリガー語（読むだけ）・セットで入れる語・ジャンルと「保存」。</summary>
    private void LoraFields(LocalModel model, Action<string[]> triggersFound)
    {
        var key = CreateHub.LoraKey(model.Name);
        Label("トリガー語（この語を書くと効きます）");
        var triggers = new TextBox { Style = (Style)FindResource("Area"), IsReadOnly = true, MinHeight = 0, Text = string.Join(", ", model.Sidecar?.TrainedWords ?? []) };
        System.Windows.Automation.AutomationProperties.SetName(triggers, "トリガー語");
        Detail.Children.Add(triggers);
        if (triggers.Text.Length == 0)
            _ = GuessTriggersAsync(model, triggers, triggersFound);

        Label("セットで入れる語（LoRAを選ぶと、プロンプトにいっしょに入ります）");
        var words = new TextBox { Style = (Style)FindResource("Area"), MinHeight = 60, Tag = "カンマで区切って書きます", Text = _hub.Setting<Dictionary<string, string>>("lora_words", []).GetValueOrDefault(key, "") };
        System.Windows.Automation.AutomationProperties.SetName(words, "セットで入れる語");
        // ダウンロードが終わった・ほかのモデルを ON にしたなどで一覧を読み直すと、この欄も作り直す。まだ保存していない語は残す
        if (_unsavedWords.TryGetValue(key, out var unsaved))
            words.Text = unsaved;
        words.TextChanged += (_, _) => _unsavedWords[key] = words.Text;
        Detail.Children.Add(words);

        Label("ジャンル");
        var genre = new ComboBox { Style = (Style)FindResource("Pick"), Width = 220, HorizontalAlignment = HorizontalAlignment.Left };
        System.Windows.Automation.AutomationProperties.SetName(genre, "ジャンル");
        var own = _hub.Setting<Dictionary<string, string>>("lora_genres", []).GetValueOrDefault(key, "");
        foreach (var (value, text) in new[] { ("", $"自動で決める（{LoraInfo.Genre(model.Name, model.Sidecar) ?? "そのほか"}）") }.Concat(LoraInfo.Genres.Select(g => (g, g))))
            genre.Items.Add(new ComboBoxItem { Content = text, Tag = value });
        genre.SelectedIndex = Math.Max(0, genre.Items.Cast<ComboBoxItem>().ToList().FindIndex(i => (string)i.Tag == own));
        Detail.Children.Add(genre);

        var save = Button("保存", "SmallButton", () =>
        {
            var said = string.Join(", ", words.Text.Split([',', '、', '\n'], StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries).Distinct());
            var picked = (genre.SelectedItem as ComboBoxItem)?.Tag as string ?? "";
            string? error;
            try { error = _hub.SetMapSetting("lora_words", key, said) ?? _hub.SetMapSetting("lora_genres", key, picked); }
            catch (Exception e) when (e is SqliteException or KilnSettingsBrokenException or IOException) { error = e.Message; }
            if (error is null)
                _unsavedWords.Remove(key);
            _shell.StatusText = error is null ? $"「{model.Title}」を保存しました" : "保存できませんでした: " + error;
            if (error is null && picked != own)
                _hub.RaiseModels(); // ジャンルを変えたら、まとまりを並べ直す
        });
        save.Margin = new Thickness(0, 10, 0, 0);
        save.HorizontalAlignment = HorizontalAlignment.Left;
        Detail.Children.Add(save);
    }

    /// <summary>「セットで入れる語」の、まだ保存していない書きかけ（LoRA ごと）。</summary>
    private readonly Dictionary<string, string> _unsavedWords = [];

    private async Task GuessTriggersAsync(LocalModel model, TextBox box, Action<string[]> found)
    {
        var words = await Task.Run(() => LoraInfo.FileTriggers(model.Path));
        box.Text = string.Join(", ", words);
        box.Tag = "書かれていません（なくても効くLoRAもあります）";
        if (words.Length > 0)
            found(words);
    }

    /// <summary>このモデル・LoRA で作った画像（採用したものを先に、新しい順に 24 枚）。</summary>
    private async Task ShotsAsync(LocalModel model)
    {
        var turn = _detailTurn;
        var items = await Task.Run(() =>
        {
            try { return model.Kind == "LORA" ? _hub.Store.ImagesWithLora(model.Name, 24) : _hub.Store.ImagesWithCheckpoint(model.Name, 24); }
            catch (SqliteException) { return []; }
        });
        if (turn != _detailTurn)
            return;
        var label = Label(items.Count > 0 ? $"これで作った画像（{items.Count:N0} 枚）" : "これで作った画像", 18);
        if (items.Count == 0)
        {
            Detail.Children.Add(new TextBlock { Style = (Style)FindResource("Sub"), Text = "まだありません。", TextWrapping = TextWrapping.Wrap });
            return;
        }
        var wall = new ShotWall(this, _shell, 120);
        wall.Show(items.Select(i => Shot.Of(new ResultItem(i))));
        Detail.Children.Add(wall);
        await wall.Loading;
    }

    private TextBlock Label(string text, double top = 14)
    {
        var label = new TextBlock { Style = (Style)FindResource("FieldLabel"), Margin = new Thickness(0, top, 0, 6), TextWrapping = TextWrapping.Wrap };
        FormParts.Fill(label, text, (Brush)FindResource("SubtleTextBrush"));
        Detail.Children.Add(label);
        return label;
    }

    private Button Button(string text, string style, Action act)
    {
        var button = new Button { Style = (Style)FindResource(style), Content = text, Margin = new Thickness(0, 0, 8, 6) };
        button.Click += (_, _) => act();
        return button;
    }
}
