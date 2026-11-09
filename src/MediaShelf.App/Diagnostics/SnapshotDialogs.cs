using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using MediaShelf.App.Services;
using MediaShelf.App.ViewModels;
using MediaShelf.App.Views;
using MediaShelf.Core.Catalog;

namespace MediaShelf.App.Diagnostics;

/// <summary>
/// 画面書き出し用のダイアログ。アプリが実際に渡す見出し・一覧で確認画面を組み立てて覚え、
/// 表示はせずにキャンセルを返す（ファイルは変えない）。描画は <see cref="Render"/> で行う。
/// </summary>
internal sealed class SnapshotDialogs(string? renameTo) : IDialogService
{
    public Window? Captured { get; private set; }

    public string? PickFolder(string title) => null;

    public string? PromptRename(string heading, string currentName, string? extension, Func<string, RenamePreview> preview)
    {
        var dialog = new RenameDialog(heading, currentName, extension, preview);
        if (renameTo is not null)
            dialog.NameBox.Text = renameTo; // 入力したあとの状態（プレビューと検証の結果）を描く
        Captured = dialog;
        return null;
    }

    public bool Confirm(string heading, string message, IReadOnlyList<string> details, string confirmText)
    {
        // v0.75.0: バックアップ先を揃える確認の一時フォルダー（ユーザー名を含む）を架空のドライブにする
        Captured = new ConfirmDialog(heading, message, details.Select(MaskBackupPath).ToList(), confirmText);
        return false;
    }

    public TagEditResult? EditTags(TagEditRequest request)
    {
        Captured = new TagDialog(request);
        return null;
    }

    public string? PromptText(string heading, string message, string initial, string confirmText,
        IReadOnlyList<string> suggestions, Func<string, string?> validate)
    {
        var dialog = new PromptDialog(heading, message, initial, confirmText, suggestions, validate);
        if (renameTo is not null)
            dialog.InputBox.Text = renameTo; // 入力したあとの状態（検証の結果）を描く
        Captured = dialog;
        return null;
    }

    public string? Choose(string heading, string message, IReadOnlyList<string> options, string? selected, string confirmText)
    {
        Captured = new ChoiceDialog(heading, message, options, selected, confirmText);
        return null;
    }

    public GameSettings? EditGameSettings(string heading, IReadOnlyList<string> candidates, GameSettings current,
        Func<GameSettings, string?> validate)
    {
        Captured = new GameSettingsDialog(heading, candidates, current, validate);
        return null;
    }

    public void ShowAiPrompt(string heading, MediaShelf.Reading.AiPromptInfo info, Func<string, bool> copy) =>
        Captured = new AiPromptDialog(heading, info, copy);

    /// <summary>「画面で試す」の書き出しで、開く前に進めておく操作（見本の状態を作る）。</summary>
    public Action<GuidePracticeViewModel>? PreparePractice { get; init; }

    public void ShowPractice(GuidePracticeViewModel practice)
    {
        PreparePractice?.Invoke(practice);
        Captured = new PracticeWindow(practice);
    }

    /// <summary>整理の練習の書き出しで、開く前に進めておく操作。</summary>
    public Action<DestinationPracticeViewModel>? PrepareDestinationPractice { get; init; }

    public void ShowDestinationPractice(DestinationPracticeViewModel practice)
    {
        PrepareDestinationPractice?.Invoke(practice);
        Captured = new DestinationPracticeWindow(practice);
    }

    /// <summary>開く練習（v0.49.0）の書き出しで、開く前に進めておく操作。</summary>
    public Action<OpenPracticeViewModel>? PrepareOpenPractice { get; init; }

    public void ShowOpenPractice(OpenPracticeViewModel practice)
    {
        PrepareOpenPractice?.Invoke(practice);
        Captured = new OpenPracticeWindow(practice);
    }

    /// <summary>まとめ方の練習（v0.75.0）の書き出しで、開く前に進めておく操作。</summary>
    public Action<GroupingPracticeViewModel>? PrepareGroupingPractice { get; init; }

    /// <summary>v0.76.0: まとめ方の練習で、右クリックのメニュー（"tree" / "cards"）を開いたように描く。</summary>
    public string? GroupingMenuPreview { get; init; }

    public void ShowGroupingPractice(GroupingPracticeViewModel practice)
    {
        PrepareGroupingPractice?.Invoke(practice);
        var window = new GroupingPracticeWindow(practice);
        if (GroupingMenuPreview is { } menu)
            window.ShowMenuPreview(menu == "cards");
        Captured = window;
    }

    public MediaEditRequest? EditMedia(string heading, MediaEditRequest initial, MediaEditRequest? defaults, Func<MediaEditRequest, string?> validate,
        MediaEditOptions? options = null)
    {
        // v0.63.0: バックアップ先の一時フォルダー（ユーザー名を含む）を架空のドライブにする
        if (options?.DescribeBackup is { } describe)
            options = options with { DescribeBackup = f => describe(f) is var info ? info with { Text = MaskBackupPath(info.Text) } : info };
        Captured = new MediaDialog(heading, initial, defaults, validate, options);
        return null;
    }

    private static string MaskBackupPath(string text) =>
        System.Text.RegularExpressions.Regex.Replace(text, @"[A-Za-z]:\\[^（」\s]*?\\backup(-video)?\\", @"D:\");

    /// <summary>
    /// ウィンドウの中身を取り出し、ウィンドウの背景・文字の設定を引き継いだ枠に入れて描く。
    /// Windows が描くタイトルバーは含まない。
    /// </summary>
    public static FrameworkElement Render(Window dialog, out int width, out int height)
    {
        var content = (UIElement)dialog.Content;
        dialog.Content = null;
        var host = new Border
        {
            Background = dialog.Background,
            BorderBrush = (System.Windows.Media.Brush)dialog.FindResource("BorderBrush"),
            BorderThickness = new Thickness(1),
            Width = dialog.Width,
            Child = content,
            DataContext = dialog.DataContext, // バインドで描く画面（練習の画面）のため
        };
        host.Resources.MergedDictionaries.Add(new ResourceDictionary { Source = new Uri("/MediaShelf;component/Themes/Theme.xaml", UriKind.Relative) });
        TextElement.SetFontFamily(host, dialog.FontFamily);
        TextElement.SetFontSize(host, dialog.FontSize);
        TextElement.SetForeground(host, dialog.Foreground);
        // 高さの決まったウィンドウ（練習の画面など）はその高さで描く
        if (dialog.SizeToContent == SizeToContent.Manual && !double.IsNaN(dialog.Height))
            host.Height = dialog.Height;
        host.Measure(new Size(dialog.Width, double.PositiveInfinity));
        width = (int)Math.Ceiling(dialog.Width);
        height = (int)Math.Ceiling(host.DesiredSize.Height);
        dialog.Close();
        return host;
    }
}
