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

    public NewFolderAnswer? AskNewFolder(NewFolderRequest request)
    {
        Captured = new NewFolderDialog(renameTo is null ? request : request with { Name = renameTo });
        return null;
    }

    public BulkRenameRule? PromptBulkRename(string heading, string sampleName, Func<BulkRenameRule, RenamePreview> preview)
    {
        var dialog = new BulkRenameDialog(heading, sampleName, preview);
        if (renameTo is not null)
            dialog.UseNumbering(renameTo); // 連番にした状態（プレビュー）を描く
        Captured = dialog;
        return null;
    }

    public bool Confirm(string heading, string message, IReadOnlyList<string> details, string confirmText)
    {
        // 完全バックアップの確認の一時フォルダー（ユーザー名を含む）を架空のドライブにする
        Captured = new ConfirmDialog(heading, message, details.Select(MaskBackupPath).ToList(), confirmText);
        return false;
    }

    public void CompareVideos(ViewModels.VideoCompareViewModel compare) => Captured = new VideoCompareWindow(compare);

    public bool ConfirmMirror(MirrorConfirmation confirmation)
    {
        // 完全バックアップの確認（2026-11-20）。一時フォルダー（ユーザー名を含む）は架空のドライブにする
        Captured = new MirrorConfirmDialog(confirmation with
        {
            Pairs = [.. confirmation.Pairs.Select(p => p with
            {
                Source = MaskBackupPath(p.Source + "\\").TrimEnd('\\'),
                Target = MaskBackupPath(p.Target + "\\").TrimEnd('\\'),
                Details = [.. p.Details.Select(MaskBackupPath)],
            })],
        });
        return false;
    }

    public TagEditResult? EditTags(TagEditRequest request)
    {
        Captured = new TagDialog(request);
        return null;
    }

    public (string? Id, string Name)? PickCollection(string heading, IReadOnlyList<(string Id, string Name, string Detail)> choices, Func<string, string?> validate)
    {
        Captured = new CollectionPickDialog(heading, choices, validate);
        return null;
    }

    public (string Name, Core.Catalog.CollectionRule Rule)? EditCollectionRule(CollectionRuleRequest request)
    {
        Captured = new CollectionRuleDialog(request);
        return null;
    }

    public PinAnswer AskPin(PinRequest request)
    {
        Captured = new PinDialog(request);
        return PinAnswer.Cancel;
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

    public string? PromptLines(string heading, string message, string initial, string confirmText,
        IReadOnlyList<string> examples, Func<string, string?> validate)
    {
        var dialog = new PromptDialog(heading, MaskBackupPath(message), initial, confirmText, examples, validate, multiline: true);
        if (renameTo is not null)
            dialog.InputBox.Text = initial.Length == 0 ? renameTo : initial + Environment.NewLine + renameTo; // 行を書き足したあとの状態（検証の結果）を描く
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

    public MediaEditRequest? EditMedia(string heading, MediaEditRequest initial, MediaEditRequest? defaults, Func<MediaEditRequest, string?> validate,
        MediaEditOptions? options = null)
    {
        Captured = new MediaDialog(heading, initial, defaults, validate, options);
        return null;
    }

    public IReadOnlyList<GatherChoice>? ConfirmGather(string home, IReadOnlyList<GatherItem> items)
    {
        Captured = new GatherDialog(home, items, () => null);
        return null;
    }

    public bool ShowProperties(FilePropertiesViewModel properties)
    {
        Captured = new PropertiesDialog(properties);
        return false;
    }

    public bool ShowText(TextFile file)
    {
        Captured = new TextDialog(file);
        return false;
    }

    public void ShowRecycleBin(RecycleBinViewModel bin) => Captured = new RecycleBinDialog(bin);

    public void ShowShopNews(IReadOnlyList<ShopNewsCard> cards, Action<ShopNewsCard> open) => Captured = new ShopNewsDialog(cards, open);

    public AlbumAnswer? PickAlbums(IReadOnlyList<AlbumChoice> albums)
    {
        Captured = new AlbumDialog(albums);
        return null;
    }

    public bool FindShops(ShopFindViewModel finder)
    {
        Captured = new ShopFindDialog(finder);
        return false;
    }

    public IReadOnlyList<MissingFolderChoice>? ConfirmMissingFolders(IReadOnlyList<MissingFolder> folders)
    {
        Captured = new MissingFoldersDialog(folders, () => null);
        return null;
    }

    private static string MaskBackupPath(string text) =>
        System.Text.RegularExpressions.Regex.Replace(text, @"[A-Za-z]:\\[^（」\s]*?\\mirror(-backup)?\\", @"D:\");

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
