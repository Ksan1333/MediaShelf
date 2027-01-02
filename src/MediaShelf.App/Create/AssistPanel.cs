using System.Windows;
using System.Windows.Controls;
using MediaShelf.App.Collect;
using MediaShelf.App.ViewModels;
using MediaShelf.Creating;

namespace MediaShelf.App.Create;

/// <summary>
/// 「Venice に考えてもらう」の欄（プロンプトの窓のいちばん上）。希望を日本語で書くと案が 3 つ返り、1 回押すと使える・題名つきで保存できる。
/// 使わない設定のときは、始め方の 1 行だけを出す。
/// </summary>
internal sealed class AssistPanel : StackPanel
{
    private readonly ShellViewModel _shell;
    private readonly CreateHub _hub;
    private readonly FormParts _parts;
    private readonly Func<string> _body;
    private readonly Func<PromptSetting> _setting;
    private readonly Action<PromptIdea> _use;
    private readonly StackPanel _ideas = new();
    private TextBox? _wish;
    private Button? _think, _change;
    private TextBlock? _note;
    private CancellationTokenSource? _asking;
    private string _wished = "";
    private bool _isSentShown;

    public AssistPanel(FrameworkElement owner, ShellViewModel shell, CreateHub hub, Func<string> body, Func<PromptSetting> setting, Action<PromptIdea> use)
    {
        (_shell, _hub, _body, _setting, _use) = (shell, hub, body, setting, use);
        _parts = new FormParts(owner, ShowButtons);
        Show();
    }

    /// <summary>試験・見本で、つなぐ相手を替える。</summary>
    internal Func<VeniceClient> Client { get; set; } = VeniceClient.Stored;

    internal IReadOnlyList<PromptIdea> Ideas { get; private set; } = [];

    /// <summary>設定が変わったら作り直す。</summary>
    public void Show()
    {
        Children.Clear();
        var settings = VeniceSettings.Of(_hub);
        if (!settings.IsOn)
        {
            var start = _parts.Button("Veniceに考えてもらう…", () => _shell.ShowSettings("作る"));
            (start.HorizontalAlignment, start.Margin, start.ToolTip) = (HorizontalAlignment.Left, new Thickness(0, 0, 0, 14), "日本語の希望から、外部のAI（Venice）がプロンプトを考えます。設定の「作る」で鍵を登録すると使えます");
            Children.Add(start);
            return;
        }
        _parts.Label(this, "Veniceに考えてもらう（作りたい絵か、直してほしい所を日本語で）", 0);
        _wish = _parts.Box(this, "Veniceに頼むこと", "例：雨上がりの夜の街、ネオンが水たまりに映る。大人の女性が傘をたたんでいる", () => _wished, t => _wished = t, 56);
        var row = _parts.Row(this, 8);
        row.Children.Add(_think = _parts.Button("案を3つ出す", () => _ = AskAsync(false)));
        row.Children.Add(_change = _parts.Button("今のプロンプトを直す", () => _ = AskAsync(true)));
        row.Children.Add(_parts.Button("送る内容", ShowSent));
        _note = _parts.Text(this, "Sub", top: 6);
        Children.Add(_ideas);
        Margin = new Thickness(0, 0, 0, 18);
        ShowButtons();
    }

    internal void ShowButtons()
    {
        if (_think is null || _change is null)
            return;
        var ready = _asking is null && _wished.Trim().Length > 0;
        (_think.IsEnabled, _change.IsEnabled) = (ready, ready && _body().Trim().Length > 0);
        (_think.ToolTip, _change.ToolTip) = (_wished.Trim().Length == 0 ? "作りたい絵を書くと押せます" : null, _body().Trim().Length == 0 ? "プロンプトがあると押せます" : _wished.Trim().Length == 0 ? "直してほしい所を書くと押せます" : null);
        ToolTipService.SetShowOnDisabled(_think, true);
        ToolTipService.SetShowOnDisabled(_change, true);
    }

    /// <summary>何が Venice へ送られるかを、そのまま見せる。</summary>
    private void ShowSent()
    {
        var settings = VeniceSettings.Of(_hub);
        _note!.Text = _isSentShown ? "" : $"「{settings.ModelName}」へ、次のものと決まった指示の文を送ります。画像・ファイルの場所・生成結果は送りません。「今のプロンプトを直す」では、プロンプトも送ります。\n"
            + $"{_setting().Text(settings.SendsModels)}\n頼むこと: {(_wished.Trim().Length > 0 ? _wished.Trim() : "（まだ書いていません）")}";
        _isSentShown = !_isSentShown;
    }

    internal async Task AskAsync(bool change)
    {
        if (_asking is not null || _wished.Trim().Length == 0)
            return;
        using var asking = _asking = new CancellationTokenSource();
        (_note!.Text, _isSentShown) = (change ? "直しています…" : "考えています…", false);
        ShowButtons();
        try
        {
            using var client = Client();
            var helper = new PromptHelper(client, VeniceSettings.Of(_hub));
            Ideas = change ? [await helper.ReviseAsync(_body(), _wished, _setting(), asking.Token)] : await helper.IdeasAsync(_wished, _setting(), asking.Token);
            _note.Text = "";
            ShowIdeas();
        }
        catch (VeniceException e) { _note.Text = e.Message; }
        catch (OperationCanceledException) { _note.Text = ""; }
        finally
        {
            _asking = null;
            ShowButtons();
        }
    }

    public void Stop() => _asking?.Cancel();

    internal void Pose(string wish, IReadOnlyList<PromptIdea> ideas)
    {
        (_wished, Ideas) = (wish, ideas);
        _parts.RaiseRefresh();
        ShowIdeas();
        ShowButtons();
    }

    private void ShowIdeas()
    {
        _ideas.Children.Clear();
        foreach (var idea in Ideas)
        {
            var box = new StackPanel();
            var head = new DockPanel();
            var buttons = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Top };
            DockPanel.SetDock(buttons, Dock.Right);
            head.Children.Add(buttons);
            Button keep = null!;
            keep = _parts.Button("保存", () => Keep(idea, keep));
            keep.ToolTip = "この題名で「プロンプト」に保存します";
            buttons.Children.Add(keep);
            keep.VerticalAlignment = VerticalAlignment.Center;
            buttons.Children.Add(_parts.Button("使う", () => Use(idea), "PrimaryButton"));
            var title = _parts.Text(head, "FieldLabel", idea.Title);
            (title.FontWeight, title.VerticalAlignment, title.TextWrapping) = (FontWeights.SemiBold, VerticalAlignment.Center, TextWrapping.Wrap);
            box.Children.Add(head);
            if (idea.Note.Length > 0)
                _parts.Text(box, "Sub", idea.Note, 4);
            var body = _parts.Text(box, "Sub", idea.Body, 4);
            (body.TextWrapping, body.MaxHeight, body.TextTrimming, body.ToolTip) = (TextWrapping.Wrap, 56, TextTrimming.CharacterEllipsis, idea.Body);
            _ideas.Children.Add(new Border { Style = _parts.Style("Card"), Background = _parts.Brush("Surface2Brush"), Padding = new Thickness(14, 10, 14, 12), Margin = new Thickness(0, 8, 0, 0), Child = box });
        }
    }

    internal void Use(PromptIdea idea)
    {
        GoodPrompts.Remember(_hub, idea);
        _use(idea);
        _shell.StatusText = $"「{idea.Title}」を入れました";
    }

    private void Keep(PromptIdea idea, Button button)
    {
        try
        {
            _hub.Store.SaveRecipe(new KilnRecipe(0, idea.Title, idea.Body, _setting().BaseModel, [], idea.Note, 0, 0, 0));
            (button.Content, button.IsEnabled) = ("保存しました", false);
            _shell.StatusText = $"「{idea.Title}」を保存しました（「生成」の「保存したプロンプトから」で使えます）";
        }
        catch (Microsoft.Data.Sqlite.SqliteException e) { _shell.StatusText = "保存できませんでした: " + e.Message; }
    }
}
