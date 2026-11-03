using System.Windows;
using System.Windows.Controls;
using MediaShelf.Reading;

namespace MediaShelf.App.Views;

/// <summary>AI 生成画像の生成の情報（v0.56.0）。プロンプト・ネガティブ・設定を出し、プロンプトとネガティブは写せる。</summary>
public partial class AiPromptDialog : Window
{
    private readonly AiPromptInfo _info;
    private readonly Func<string, bool> _copy;

    public AiPromptDialog(string heading, AiPromptInfo info, Func<string, bool> copy)
    {
        InitializeComponent();
        _info = info;
        _copy = copy;
        Heading.Text = heading;
        SourceText.Text = $"{info.Source} が画像に書いた情報です（ファイルは読むだけで変えません）";
        Fill(PromptPanel, PromptBox, info.Prompt);
        Fill(NegativePanel, NegativeBox, info.NegativePrompt);
        Fill(SettingsPanel, SettingsBox, info.Settings);
    }

    private static void Fill(FrameworkElement panel, TextBox box, string? text)
    {
        box.Text = text ?? "";
        panel.Visibility = string.IsNullOrEmpty(text) ? Visibility.Collapsed : Visibility.Visible;
    }

    private void OnCopy(object sender, RoutedEventArgs e)
    {
        var (text, what) = (sender as FrameworkElement)?.Tag as string == "negative" ? (_info.NegativePrompt, "ネガティブ") : (_info.Prompt, "プロンプト");
        if (string.IsNullOrEmpty(text))
            return;
        CopiedText.Text = _copy(text) ? $"{what}をコピーしました" : $"{what}をコピーできませんでした（クリップボードが使用中）";
    }
}
