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

    public sealed class FolderEntry(MediaFolder folder, string text, bool canBackup = false, string backupText = "", bool hasOwnBackup = false)
    {
        public MediaFolder Folder { get; } = folder;
        public string Text { get; } = text;
        public bool CanBackup { get; } = canBackup;
        public string BackupText { get; } = backupText;
        public bool HasOwnBackup { get; } = hasOwnBackup;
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

    // v0.64.0: タブと「表示」タブの選択肢
    private static readonly IReadOnlyList<Choice<bool>> ViewModeChoices = [new(false, "共通の表示を使う"), new(true, "このメディアだけの表示")];

    private static readonly IReadOnlyList<Choice<(CardSize Size, bool Grid)>> LayoutChoices =
    [
        new((CardSize.Large, true), "大アイコン"), new((CardSize.Medium, true), "中アイコン"), new((CardSize.Small, true), "小アイコン"),
        new((CardSize.Medium, false), "詳細（リスト）"),
    ];

    private static readonly IReadOnlyList<Choice<SortBy>> SortChoices =
        [.. new[] { SortBy.Name, SortBy.Date, SortBy.Added, SortBy.Modified, SortBy.Size, SortBy.Kind }
            .Select(s => new Choice<SortBy>(s, ViewModels.ShellViewModel.SortLabelOf(s)))];

    private static readonly IReadOnlyList<Choice<bool>> SortOrderChoices = [new(false, "昇順"), new(true, "降順")];

    private static readonly IReadOnlyList<Choice<GroupBy>> GroupByChoices =
    [
        new(GroupBy.None, "なし"), new(GroupBy.Auto, "おまかせ"), new(GroupBy.Kind, "種類"), new(GroupBy.Folder, "フォルダー"),
        new(GroupBy.Root, "登録したフォルダー"),
    ];

    private static readonly IReadOnlyList<Choice<GroupDisplay>> GroupDisplayChoices =
        [new(GroupDisplay.Sections, "見出しで分ける"), new(GroupDisplay.Collapsed, "見出しを畳んで並べる"), new(GroupDisplay.Folders, "フォルダーにまとめる")];

    private readonly List<Choice<FrameworkElement>> _tabs = [];

    private readonly Func<MediaEditRequest, string?> _validate;
    private readonly MediaEditRequest? _defaults;
    private readonly MediaEditOptions? _options;
    private readonly ObservableCollection<FolderEntry> _folders = [];
    private readonly Dictionary<MediaFolder, string?> _backups = []; // v0.63.0: 変えた写し先（null は外す）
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
        ViewModeBox.ItemsSource = ViewModeChoices;
        LayoutBox.ItemsSource = LayoutChoices;
        SortBox.ItemsSource = SortChoices;
        SortOrderBox.ItemsSource = SortOrderChoices;
        GroupByBox.ItemsSource = GroupByChoices;
        GroupDisplayBox.ItemsSource = GroupDisplayChoices;
        // v0.64.0: タブ。表示は共通の表示を渡されたときだけ、名前の形は行があるときだけ
        _tabs.Add(new(BasicPage, "基本"));
        _tabs.Add(new(FoldersPage, "フォルダー"));
        _tabs.Add(new(GroupingPage, "作品のまとめ方"));
        if (options?.CommonView is not null)
            _tabs.Add(new(ViewPage, "表示"));
        if (options?.NamingRows is { Count: > 0 })
            _tabs.Add(new(NamingPage, "名前の形"));
        TabBox.ItemsSource = _tabs;
        TabBox.SelectedIndex = 0;
        Show(initial);
        // 基本メディアの開き方は変えられないので、札（無効の一覧）ではなく文字で出す（v0.55.1）
        var canChoose = options?.CanChooseOpenAs == true;
        OpenAsBox.Visibility = canChoose ? Visibility.Visible : Visibility.Collapsed;
        OpenAsHint.Visibility = canChoose ? Visibility.Collapsed : Visibility.Visible;
        OpenAsHint.Text = $"{(OpenAsBox.SelectedItem as Choice<MediaKind>)?.Label}（基本メディアの開き方は変えられません）";
        DefaultsButton.Visibility = defaults is null ? Visibility.Collapsed : Visibility.Visible;
        // 一括命名の名前の形（v0.61.0）。画像・足すときは出さない
        NamingList.ItemsSource = options?.NamingRows;
        NamingNote.Text = options?.NamingNote ?? "";
        NamingHelp.Text = "使える部分: " + ViewModels.ShellViewModel.NamingTokenHelp
            + "。< > で囲んだところは、中の部分が読み取れないときだけ省きます。空にすると名前を変えません。拡張子は変えません。";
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
                HasViewTab ? new MediaViewEdit(IsOwnView ? ChosenView : null) : null);
        }
    }

    /// <summary>「表示」タブ（v0.64.0）があるか。</summary>
    private bool HasViewTab => _tabs.Any(t => t.Value == ViewPage);

    private bool IsOwnView => (ViewModeBox.SelectedItem as Choice<bool>)?.Value == true;

    /// <summary>「表示」タブで選んでいる表示。</summary>
    private MediaViewSettings ChosenView
    {
        get
        {
            var layout = (LayoutBox.SelectedItem as Choice<(CardSize Size, bool Grid)>)?.Value ?? (CardSize.Medium, true);
            return new MediaViewSettings(layout.Grid ? layout.Size : _listCardSize, layout.Grid,
                (SortBox.SelectedItem as Choice<SortBy>)?.Value ?? SortBy.Name,
                (SortOrderBox.SelectedItem as Choice<bool>)?.Value == true,
                (GroupByBox.SelectedItem as Choice<GroupBy>)?.Value ?? GroupBy.Auto,
                (GroupDisplayBox.SelectedItem as Choice<GroupDisplay>)?.Value ?? GroupDisplay.Sections);
        }
    }

    /// <summary>「表示」タブの選択肢に表示を出す。</summary>
    private void ShowView(MediaViewSettings view)
    {
        // 詳細（リスト）は大きさを問わず 1 つの札（リストに戻したときの大きさは今の大きさのまま）
        LayoutBox.SelectedItem = view.IsGridView ? LayoutChoices.First(c => c.Value.Grid && c.Value.Size == view.CardSize) : LayoutChoices[^1];
        _listCardSize = view.CardSize;
        SortBox.SelectedItem = SortChoices.First(c => c.Value == view.SortBy);
        SortOrderBox.SelectedItem = SortOrderChoices.First(c => c.Value == view.SortDescending);
        GroupByBox.SelectedItem = GroupByChoices.FirstOrDefault(c => c.Value == view.GroupBy) ?? GroupByChoices[1];
        GroupDisplayBox.SelectedItem = GroupDisplayChoices.First(c => c.Value == view.GroupDisplay);
    }

    /// <summary>詳細（リスト）を選んだときに残すカードの大きさ。</summary>
    private CardSize _listCardSize = CardSize.Medium;

    private void OnTabPicked(object sender, SelectionChangedEventArgs e)
    {
        if (TabBox.SelectedItem is not Choice<FrameworkElement> tab)
            return;
        foreach (var page in new FrameworkElement[] { BasicPage, FoldersPage, GroupingPage, ViewPage, NamingPage })
            page.Visibility = page == tab.Value ? Visibility.Visible : Visibility.Collapsed;
        PageScroll.ScrollToTop();
    }

    /// <summary>名前でタブを選ぶ（画面の書き出し用）。「表示」で ownView なら「このメディアだけの表示」にする。</summary>
    public void SelectTab(string label, bool ownView = false)
    {
        TabBox.SelectedItem = _tabs.FirstOrDefault(t => t.Label == label) ?? _tabs[0];
        if (ownView)
            ViewModeBox.SelectedItem = ViewModeChoices[1];
    }

    private void OnViewModePicked(object sender, SelectionChangedEventArgs e)
    {
        // 「このメディアだけ」に切り替えたら、共通の表示から始める
        if (_loaded && IsOwnView && _options?.CommonView is { } common)
            ShowView(common);
        OnChanged(sender, e);
    }

    /// <summary>対象フォルダーの 1 行（写し先は、変えたならその内容、変えていなければ今の写し先）。</summary>
    private FolderEntry Entry(MediaFolder folder)
    {
        var text = _options?.DescribeFolder(folder) ?? folder.RelativePath;
        if (_options?.DescribeBackup is not { } describe || _options.PickBackupFolder is null)
            return new FolderEntry(folder, text);
        if (_backups.TryGetValue(folder, out var changed))
            return changed is null
                ? new FolderEntry(folder, text, true, "写しなし（決めると写し先を外します。写し先のファイルはそのまま）")
                : new FolderEntry(folder, text, true, $"写し先: {changed}（決めると登録します）", true);
        var info = describe(folder);
        return new FolderEntry(folder, text, true, info.Text, info.Own);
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

    private void OnRemoveBackup(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is not MediaFolder folder)
            return;
        // まだ登録していない写し先を選び直しただけなら、選ぶ前に戻す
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
        // v0.64.0: 表示（「既定に戻す」では共通の表示に戻す）
        var own = value.View?.Own;
        ViewModeBox.SelectedItem = ViewModeChoices[own is null ? 0 : 1];
        ShowView(own ?? _options?.CommonView ?? new MediaViewSettings());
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
        OwnViewPanel.IsEnabled = IsOwnView;
        OwnViewPanel.Opacity = OwnViewPanel.IsEnabled ? 1 : 0.5;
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
