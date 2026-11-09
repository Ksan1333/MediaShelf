using System.Collections.ObjectModel;
using System.Windows;
using System.Windows.Controls;
using MediaShelf.App.Services;
using MediaShelf.Core.Catalog;
using MediaShelf.Core.Model;

namespace MediaShelf.App.Views;

/// <summary>
/// メディアの編集（v0.54.0 名前とアイコン。v0.55.0 開き方・対象フォルダー・拡張子・まとめ方・絵文字のアイコン）。
/// validate が理由を返す間は決められない。重なりの警告・タグの引き継ぎの確認は決めたあとにアプリが出す。
/// </summary>
public partial class MediaDialog : Window
{
    public sealed record Choice<T>(T Value, string Label);

    public sealed class FolderEntry(MediaFolder folder, string text, bool canBackup = false, string backupText = "", bool hasOwnBackup = false,
        bool isSyncing = false)
    {
        public MediaFolder Folder { get; } = folder;
        public string Text { get; } = text;
        public bool CanBackup { get; } = canBackup;
        public string BackupText { get; } = backupText;
        public bool HasOwnBackup { get; } = hasOwnBackup;
        /// <summary>決めたあとにバックアップ先を揃える（v0.75.0）。</summary>
        public bool IsSyncing { get; } = isSyncing;
        public string SyncText => IsSyncing ? "揃えない" : "揃える";
    }

    public sealed class ExtensionEntry(string name, bool isChecked)
    {
        public string Name { get; } = name;
        public bool IsChecked { get; set; } = isChecked;
    }

    private static readonly IReadOnlyList<Choice<MediaKind>> OpenAsChoices =
    [
        new(MediaKind.Image, "画像ビューア"), new(MediaKind.Video, "動画プレイヤー"), new(MediaKind.Manga, "読む（ドキュメント）"),
        new(MediaKind.Audio, "音声プレイヤー"), new(MediaKind.Game, "起動（ゲーム）"),
    ];

    private static readonly IReadOnlyList<Choice<int>> DepthChoices =
        [new(FolderGrouping.Leaf, "いちばん下のフォルダーごと"), .. Enumerable.Range(1, 5).Select(n => new Choice<int>(n, $"{n} 階層目"))];

    // v0.64.0: タブ（v0.65.0 で「表示」タブはなくした。表示はメディアを開いて右クリックで変えると、そのメディアに覚える）
    private readonly List<Choice<FrameworkElement>> _tabs = [];

    private readonly Func<MediaEditRequest, string?> _validate;
    private readonly MediaEditRequest? _defaults;
    private readonly MediaEditOptions? _options;
    private readonly ObservableCollection<FolderEntry> _folders = [];
    private readonly Dictionary<MediaFolder, string?> _backups = []; // v0.63.0: 変えたバックアップ先（null は外す）
    private readonly HashSet<MediaFolder> _syncs = []; // v0.75.0: 決めたあとに揃えるバックアップ先
    private List<ExtensionEntry> _extensions = [];
    private bool _loaded;

    public MediaDialog(string heading, MediaEditRequest initial, MediaEditRequest? defaults, Func<MediaEditRequest, string?> validate,
        MediaEditOptions? options = null)
    {
        InitializeComponent();
        _validate = validate;
        _defaults = defaults;
        _options = options;
        Heading.Text = heading;
        IconBox.ItemsSource = MediaIcons.All;
        OpenAsBox.ItemsSource = OpenAsChoices;
        DepthBox.ItemsSource = DepthChoices;
        FolderList.ItemsSource = _folders;
        AddFolderButton.Visibility = options is null ? Visibility.Collapsed : Visibility.Visible;
        // v0.64.0: タブ（v0.69.0: 一括命名をなくしたので「名前の形」はなくした）
        _tabs.Add(new(BasicPage, "基本"));
        _tabs.Add(new(FoldersPage, "フォルダー"));
        _tabs.Add(new(GroupingPage, "作品のまとめ方"));
        TabBox.ItemsSource = _tabs;
        TabBox.SelectedIndex = 0;
        Show(initial);
        // 基本メディアの開き方は変えられないので、札（無効の一覧）ではなく文字で出す（v0.55.1）
        var canChoose = options?.CanChooseOpenAs == true;
        OpenAsBox.Visibility = canChoose ? Visibility.Visible : Visibility.Collapsed;
        OpenAsHint.Visibility = canChoose ? Visibility.Collapsed : Visibility.Visible;
        OpenAsHint.Text = $"{(OpenAsBox.SelectedItem as Choice<MediaKind>)?.Label}（基本メディアの開き方は変えられません）";
        DefaultsButton.Visibility = defaults is null ? Visibility.Collapsed : Visibility.Visible;
        _loaded = true;
        Refresh();
        Loaded += (_, _) => NameBox.Focus();
    }

    public MediaEditRequest Value
    {
        get
        {
            var icon = EmojiBox.Text.Trim() is { Length: > 0 } emoji ? emoji : (IconBox.SelectedItem as MediaIcons.Icon)?.Key ?? "";
            var others = OtherExtensionsBox.Text.Split([' ', ',', '、', '，', ';', '\t'], StringSplitOptions.RemoveEmptyEntries);
            var extensions = _extensions.Where(e => e.IsChecked).Select(e => e.Name)
                .Concat(others.Select(o => MediaExtensions.Normalize(o) ?? o))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();
            var rules = (FolderCheck.IsChecked == true ? GroupingRules.Folder : GroupingRules.None)
                | (NumberedCheck.IsChecked == true ? GroupingRules.NumberedNames : GroupingRules.None)
                | (SiblingsCheck.IsChecked == true ? GroupingRules.ExtensionSiblings : GroupingRules.None);
            var depth = rules.HasFlag(GroupingRules.Folder) && DepthBox.SelectedItem is Choice<int> d ? d.Value : FolderGrouping.Leaf;
            return new MediaEditRequest(NameBox.Text, icon,
                (OpenAsBox.SelectedItem as Choice<MediaKind>)?.Value ?? MediaKind.Image,
                extensions, _folders.Select(f => f.Folder).ToList(),
                rules == GroupingRules.None ? null : new FolderGrouping(rules, depth),
                PromptCheck.IsChecked == true && PromptPanel.Visibility == Visibility.Visible,
                _backups.Count == 0 ? null : _backups.Where(b => _folders.Any(f => f.Folder == b.Key)).ToDictionary(),
                _folders.Where(f => f.IsSyncing).Select(f => f.Folder).ToList() is { Count: > 0 } syncs ? syncs : null);
        }
    }

    private void OnTabPicked(object sender, SelectionChangedEventArgs e)
    {
        if (TabBox.SelectedItem is not Choice<FrameworkElement> tab)
            return;
        foreach (var page in new FrameworkElement[] { BasicPage, FoldersPage, GroupingPage })
            page.Visibility = page == tab.Value ? Visibility.Visible : Visibility.Collapsed;
        PageScroll.ScrollToTop();
    }

    /// <summary>名前でタブを選ぶ（画面の書き出し用）。</summary>
    public void SelectTab(string label) => TabBox.SelectedItem = _tabs.FirstOrDefault(t => t.Label == label) ?? _tabs[0];

    /// <summary>対象フォルダーの 1 行（バックアップ先は、変えたならその内容、変えていなければ今のバックアップ先）。</summary>
    private FolderEntry Entry(MediaFolder folder)
    {
        var text = _options?.DescribeFolder(folder) ?? folder.RelativePath;
        if (_options?.DescribeBackup is not { } describe || _options.PickBackupFolder is null)
            return new FolderEntry(folder, text);
        var syncing = _syncs.Contains(folder);
        var syncNote = syncing ? "。決めたあとで、元と同じ構成に揃えます（中身を確かめてから）" : "";
        if (_backups.TryGetValue(folder, out var changed))
            return changed is null
                ? new FolderEntry(folder, text, true, "写しなし（決めるとバックアップ先を外します。バックアップ先のファイルはそのまま）")
                : new FolderEntry(folder, text, true, $"バックアップ先: {changed}（決めると登録します）{syncNote}", true, syncing);
        var info = describe(folder);
        return new FolderEntry(folder, text, true, info.Own ? info.Text + syncNote : info.Text, info.Own, syncing && info.Own);
    }

    private void ReplaceEntry(MediaFolder folder)
    {
        var index = _folders.ToList().FindIndex(f => f.Folder == folder);
        if (index >= 0)
            _folders[index] = Entry(folder);
    }

    private void OnPickBackup(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is not MediaFolder folder || _options?.PickBackupFolder?.Invoke(folder) is not { } path)
            return;
        _backups[folder] = path;
        ReplaceEntry(folder);
    }

    /// <summary>「揃える」: 決めたあとに、バックアップ先を元と同じ構成にする（もう一度押すとやめる。v0.75.0）。</summary>
    private void OnSyncBackup(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is not MediaFolder folder)
            return;
        if (!_syncs.Remove(folder))
            _syncs.Add(folder);
        ReplaceEntry(folder);
    }

    private void OnRemoveBackup(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is not MediaFolder folder)
            return;
        _syncs.Remove(folder);
        // まだ登録していないバックアップ先を選び直しただけなら、選ぶ前に戻す
        if (_backups.TryGetValue(folder, out var changed) && changed is not null && _options?.DescribeBackup?.Invoke(folder) is { Own: false })
            _backups.Remove(folder);
        else
            _backups[folder] = null;
        ReplaceEntry(folder);
    }

    private void Show(MediaEditRequest value)
    {
        var wasLoaded = _loaded;
        _loaded = false;
        NameBox.Text = value.Name;
        IconBox.SelectedItem = MediaIcons.All.FirstOrDefault(i => i.Key == value.Icon);
        EmojiBox.Text = MediaIcons.IsEmoji(value.Icon) ? value.Icon : "";
        OpenAsBox.SelectedItem = OpenAsChoices.FirstOrDefault(c => c.Value == value.OpenAs) ?? OpenAsChoices[0];
        _folders.Clear();
        _backups.Clear();
        _syncs.Clear();
        foreach (var folder in value.Folders ?? [])
            _folders.Add(Entry(folder));
        ShowExtensions(value.OpenAs, value.Extensions ?? []);
        var grouping = value.Grouping;
        FolderCheck.IsChecked = grouping?.Has(GroupingRules.Folder) == true;
        NumberedCheck.IsChecked = grouping?.Has(GroupingRules.NumberedNames) == true;
        SiblingsCheck.IsChecked = grouping?.Has(GroupingRules.ExtensionSiblings) == true;
        DepthBox.SelectedItem = DepthChoices.FirstOrDefault(c => c.Value == (grouping?.Depth ?? FolderGrouping.Leaf)) ?? DepthChoices[0];
        PromptCheck.IsChecked = value.ReadAiPrompt;
        ShowPromptPanel(value.OpenAs);
        _loaded = wasLoaded;
        Refresh();
    }

    /// <summary>開き方の候補をチェックで並べ、候補にない拡張子は「その他の拡張子」に書く。</summary>
    private void ShowExtensions(MediaKind openAs, IReadOnlyList<string> selected)
    {
        var candidates = MediaExtensions.CandidatesOf(openAs);
        var chosen = selected.Select(e => MediaExtensions.Normalize(e) ?? e).ToList();
        _extensions = candidates.Select(c => new ExtensionEntry(c, chosen.Contains(c))).ToList();
        ExtensionList.ItemsSource = _extensions;
        OtherExtensionsBox.Text = string.Join(", ", chosen.Where(c => !candidates.Contains(c)));
    }

    private void OnChanged(object sender, RoutedEventArgs e)
    {
        if (_loaded)
            Refresh();
    }

    private void OnIconPicked(object sender, SelectionChangedEventArgs e)
    {
        if (_loaded && IconBox.SelectedItem is not null && EmojiBox.Text.Length > 0)
            EmojiBox.Text = "";
        OnChanged(sender, e);
    }

    private void OnEmojiChanged(object sender, TextChangedEventArgs e)
    {
        if (_loaded && EmojiBox.Text.Trim().Length > 0)
            IconBox.SelectedItem = null;
        OnChanged(sender, e);
    }

    private void OnOpenAsPicked(object sender, SelectionChangedEventArgs e)
    {
        if (!_loaded || OpenAsBox.SelectedItem is not Choice<MediaKind> choice)
            return;
        // 開き方を変えたら、その開き方の初期の拡張子をチェックし直す（新しい形式は外す。書いた「その他」は残す）
        var others = OtherExtensionsBox.Text;
        ShowExtensions(choice.Value, MediaExtensions.DefaultsOf(choice.Value));
        ShowPromptPanel(choice.Value);
        OtherExtensionsBox.Text = others;
        Refresh();
    }

    /// <summary>「AI 生成画像のプロンプトを読む」は開き方が画像のときだけ出す（v0.56.0）。</summary>
    private void ShowPromptPanel(MediaKind openAs) =>
        PromptPanel.Visibility = openAs == MediaKind.Image ? Visibility.Visible : Visibility.Collapsed;

    private void OnGroupingChanged(object sender, RoutedEventArgs e) => OnChanged(sender, e);

    private void OnAddFolder(object sender, RoutedEventArgs e)
    {
        if (_options?.PickFolder() is not { } folder || _folders.Any(f => f.Folder == folder))
            return;
        _folders.Add(Entry(folder));
        Refresh();
    }

    private void OnRemoveFolder(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is MediaFolder folder && _folders.FirstOrDefault(f => f.Folder == folder) is { } entry)
        {
            _folders.Remove(entry);
            Refresh();
        }
    }

    private void Refresh()
    {
        var value = Value;
        var error = _validate(value);
        ErrorText.Text = error ?? (value.Folders is { Count: > 0 }
            ? $"左の一覧に「{value.Name.Trim()}」と出します。作品のまとめ方: {value.Grouping?.Describe() ?? FolderGrouping.Auto.Describe()}"
            : $"左の一覧に「{value.Name.Trim()}」と出します（対象フォルダーがないので、まだ何も出ません）");
        ErrorText.Foreground = (System.Windows.Media.Brush)FindResource(error is null ? "Accent2Brush" : "DangerBrush");
        OkButton.IsEnabled = error is null;
        NoFolderText.Visibility = _folders.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        DepthPanel.IsEnabled = FolderCheck.IsChecked == true;
        DepthPanel.Opacity = DepthPanel.IsEnabled ? 1 : 0.5;
    }

    private void OnDefaults(object sender, RoutedEventArgs e)
    {
        if (_defaults is not null)
            Show(_defaults);
    }

    private void OnOk(object sender, RoutedEventArgs e)
    {
        if (_validate(Value) is not null)
            return;
        DialogResult = true;
    }
}
