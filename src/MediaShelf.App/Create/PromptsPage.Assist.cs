using System.Windows;
using System.Windows.Controls;

namespace MediaShelf.App.Create;

// ワイルドカードを Venice に直してもらう（2027-01-02 ユーザー「ワイルドカードも修正させたりしたい」）
public sealed partial class PromptsPage
{
    /// <summary>試験で、つなぐ相手を替える。</summary>
    internal Func<VeniceClient> Venice { get; set; } = VeniceClient.Stored;

    /// <summary>頼んでいる間の作業（テスト）。</summary>
    internal Task Assisting { get; private set; } = Task.CompletedTask;

    /// <summary>語の欄の下。足す語・消す語を見せて、押したら欄に入れる（「保存」を押すまでは書かない）。</summary>
    private void WildcardAssist(TextBox name, TextBox items)
    {
        var settings = VeniceSettings.Of(_hub);
        var box = new StackPanel { Margin = new Thickness(0, 16, 0, 0) };
        var parts = new FormParts(this, () => { });
        Form.Children.Add(box);
        if (!settings.IsOn)
        {
            var start = parts.Button("Veniceに直してもらう…", () => _shell.ShowSettings("作る"));
            (start.HorizontalAlignment, start.ToolTip) = (HorizontalAlignment.Left, "語を足す・消すのを、外部のAI（Venice）に頼めます。設定の「作る」で鍵を登録すると使えます");
            box.Children.Add(start);
            return;
        }
        var wish = "";
        Button ask = null!;
        TextBlock note = null!;
        var plan = new StackPanel();
        parts.Label(box, "Veniceに直してもらう（名前・今の語・頼むことを送ります）", 0);
        parts.Box(box, "Veniceに頼むこと", "例：冬の服を10個足して、似ているものは消して", () => wish, t =>
        {
            wish = t;
            ask.IsEnabled = wish.Trim().Length > 0;
        });
        var row = parts.Row(box, 8);
        row.Children.Add(ask = parts.Button("案を出す", () => Assisting = AskAsync()));
        ask.IsEnabled = false;
        note = parts.Text(box, "Sub", top: 6);
        box.Children.Add(plan);

        string[] Now() => [.. items.Text.Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)];

        async Task AskAsync()
        {
            (ask.IsEnabled, note.Text) = (false, "考えています…");
            plan.Children.Clear();
            try
            {
                using var client = Venice();
                var made = await new PromptHelper(client, VeniceSettings.Of(_hub)).WildcardAsync(name.Text.Trim(), Now(), wish);
                note.Text = made.Note;
                if (made.Add.Length > 0)
                    Words("足す語", made.Add);
                if (made.Remove.Length > 0)
                    Words("消す語", made.Remove);
                var use = parts.Button("この案を欄に入れる", () =>
                {
                    items.Text = string.Join(Environment.NewLine, made.Apply(Now()));
                    plan.Children.Clear();
                    note.Text = "欄に入れました。よければ「保存」を押してください";
                }, "PrimaryButton");
                (use.HorizontalAlignment, use.Margin) = (HorizontalAlignment.Left, new Thickness(0, 10, 0, 0));
                plan.Children.Add(use);
            }
            catch (VeniceException e) { note.Text = e.Message; }
            finally { ask.IsEnabled = wish.Trim().Length > 0; }
        }

        void Words(string title, string[] words)
        {
            parts.Label(plan, $"{title}（{words.Length:N0}）", 8);
            parts.Text(plan, "Sub", string.Join("、", words)).TextWrapping = TextWrapping.Wrap;
        }
    }
}
