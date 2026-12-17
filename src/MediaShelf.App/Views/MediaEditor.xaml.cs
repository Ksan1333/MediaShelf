using System.Collections.ObjectModel;
using System.Windows;
using System.Windows.Controls;
using MediaShelf.App.Services;
using MediaShelf.Core.Catalog;
using MediaShelf.Core.Model;

namespace MediaShelf.App.Views;

/// <summary>
/// メディアの設定の中身（2026-11-12。前は MediaDialog の窓にタブで分けていた）。設定の「メディア」の行の下にその場で開き、
/// メディアを足す窓（MediaDialog）でも使う。validate が理由を返す間は保存できない。重なりの警告・タグの引き継ぎの確認は保存したあとにアプリが出す。
/// 一覧での分け方は出さない（受け取った値をそのまま返す。変えるのは一覧の右クリック「グループで表示」）。
/// </summary>
public partial class MediaEditor : UserControl
{
    public sealed record Choice<T>(T Value, string Label);

    public sealed class FolderEntry(MediaFolder folder, string text)
    {
        public MediaFolder Folder { get; } = folder;
        public string Text { get; } = text;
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
        [new(FolderGrouping.Leaf, "いちばん下"), .. Enumerable.Range(1, 5).Select(n => new Choice<int>(n, $"{n} 段目"))];

    private readonly Func<MediaEditRequest, string?> _validate;
    private readonly MediaEditRequest _initial;
    private readonly MediaEditRequest? _defaults;
    private readonly MediaEditOptions? _options;
    private readonly ObservableCollection<FolderEntry> _folders = [];
    private readonly ObservableCollection<FolderEntry> _excluded = [];
    private List<ExtensionEntry> _extensions = [];
    private bool _loaded;

    public MediaEditor(MediaEditRequest initial, MediaEditRequest? defaults, Func<MediaEditRequest, string?> validate,
        MediaEditOptions? options = null, string okText = "保存")
    {
        InitializeComponent();
        _initial = initial;
        _validate = validate;
        _defaults = defaults;
        _options = options;
        OkButton.Content = okText;
        IconBox.ItemsSource = MediaIcons.All;
        OpenAsBox.ItemsSource = OpenAsChoices;
        DepthBox.ItemsSource = DepthChoices;
        FolderList.ItemsSource = _folders;
        ExcludedList.ItemsSource = _excluded;
        AddFolderButton.Visibility = options is null ? Visibility.Collapsed : Visibility.Visible;
        Show(initial);
        // 基本メディアの開き方は変えられないので、札（無効の一覧）ではなく文字で出す（v0.55.1）
        var canChoose = options?.CanChooseOpenAs == true;
        OpenAsBox.Visibility = canChoose ? Visibility.Visible : Visibility.Collapsed;
        OpenAsHint.Visibility = canChoose ? Visibility.Collapsed : Visibility.Visible;
        OpenAsHint.Text = $"{(OpenAsBox.SelectedItem as Choice<MediaKind>)?.Label}（基本メディアの開き方は変えられません）";
        DefaultsButton.Visibility = defaults is null ? Visibility.Collapsed : Visibility.Visible;
        if (options?.AutoFolder is not null)
        {
            AdvancedTitle.Text = "詳しい設定: ファイルの種類・作品のまとめ方（";
            ShowAdvanced(false);
        }
        // まとめ方を変えてあるメディアは、詳しい設定を開いておく（変えてあることが見えるように）
        if (initial.Grouping is { } g && g != FolderGrouping.Auto)
            ShowAdvanced(true);
        _loaded = true;
        Refresh();
    }

    /// <summary>保存を押した（検査を通った値）。</summary>
    public event Action<MediaEditRequest>? Saved;

    /// <summary>やめるを押した。</summary>
    public event Action? Cancelled;

    /// <summary>名前の欄に入る（開いたとき）。</summary>
    public void FocusName() => NameBox.Focus();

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
                _initial.ListGroupBy, _initial.ListDisplay, _excluded.Select(f => f.Folder).ToList(),
                VolumeCheck.IsChecked == true && VolumePanel.Visibility == Visibility.Visible);
        }
    }

    /// <summary>「フォルダー 1 つを 1 作品」の深さの例。</summary>
    private static string DepthExampleOf(int depth) => depth switch
    {
        1 => "CG ＞ 作者A ＞ 作品1 ＞ 絵.jpg → 「作者A」が 1 作品",
        2 => "CG ＞ 作者A ＞ 作品1 ＞ 絵.jpg → 「作品1」が 1 作品",
        FolderGrouping.Leaf => "CG ＞ 作者A ＞ 作品1 ＞ 差分 ＞ 絵.jpg → 「差分」が 1 作品",
        var n => $"CG の下の {n} 段目のフォルダーが 1 作品",
    };

    /// <summary>詳しい設定を開く・畳む。</summary>
    public void ShowAdvanced(bool show)
    {
        AdvancedPanel.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
        if (_options?.AutoFolder is not null) // 足すとき
            DetailPanel.Visibility = AdvancedPanel.Visibility;
        AdvancedChevron.Text = show ? "" : "";
    }

    private void OnToggleAdvanced(object sender, RoutedEventArgs e) => ShowAdvanced(AdvancedPanel.Visibility != Visibility.Visible);

    private FolderEntry Entry(MediaFolder folder) => new(folder, _options?.DescribeFolder(folder) ?? folder.RelativePath);

    private void Show(MediaEditRequest value)
    {
        var wasLoaded = _loaded;
        _loaded = false;
        NameBox.Text = value.Name;
        IconBox.SelectedItem = MediaIcons.All.FirstOrDefault(i => i.Key == value.Icon);
        EmojiBox.Text = MediaIcons.IsEmoji(value.Icon) ? value.Icon : "";
        OpenAsBox.SelectedItem = OpenAsChoices.FirstOrDefault(c => c.Value == value.OpenAs) ?? OpenAsChoices[0];
        _folders.Clear();
        foreach (var folder in value.Folders ?? [])
            _folders.Add(Entry(folder));
        _excluded.Clear();
        foreach (var folder in value.ExcludedFolders ?? [])
            _excluded.Add(Entry(folder));
        ShowExtensions(value.OpenAs, value.Extensions ?? []);
        var grouping = value.Grouping;
        FolderCheck.IsChecked = grouping?.Has(GroupingRules.Folder) == true;
        NumberedCheck.IsChecked = grouping?.Has(GroupingRules.NumberedNames) == true;
        SiblingsCheck.IsChecked = grouping?.Has(GroupingRules.ExtensionSiblings) == true;
        DepthBox.SelectedItem = DepthChoices.FirstOrDefault(c => c.Value == (grouping?.Depth ?? FolderGrouping.Leaf)) ?? DepthChoices[0];
        AutoRadio.IsChecked = FolderCheck.IsChecked != true;
        PromptCheck.IsChecked = value.ReadAiPrompt;
        VolumeCheck.IsChecked = value.MergeVolumes;
        ShowPromptPanel(value.OpenAs);
        _loaded = wasLoaded;
        Refresh();
    }

    /// <summary>開き方の候補をチェックで並べ、候補にない拡張子は「その他」に書く。</summary>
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

    /// <summary>「AI 生成画像のプロンプトを読む」は開き方が画像のときだけ（v0.56.0）、「巻を 1 つの zip にまとめる」は本のときだけ出す（2026-12-01）。</summary>
    private void ShowPromptPanel(MediaKind openAs)
    {
        PromptPanel.Visibility = openAs == MediaKind.Image ? Visibility.Visible : Visibility.Collapsed;
        VolumePanel.Visibility = openAs == MediaKind.Manga ? Visibility.Visible : Visibility.Collapsed;
    }

    private void OnAddFolder(object sender, RoutedEventArgs e)
    {
        // 2026-11-21: 複数選べる（もう入っているものは足さない）
        var added = false;
        foreach (var folder in _options?.PickFolder() ?? [])
        {
            if (_folders.Any(f => f.Folder == folder))
                continue;
            _folders.Add(Entry(folder));
            added = true;
        }
        if (added)
            Refresh();
    }

    private void OnRemoveFolder(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is MediaFolder folder && _folders.FirstOrDefault(f => f.Folder == folder) is { } entry)
        {
            _folders.Remove(entry);
            // 対象から外したフォルダーの中の除外は、もう要らない
            foreach (var inside in _excluded.Where(e => !_folders.Any(f => e.Folder.IsInside(f.Folder))).ToList())
                _excluded.Remove(inside);
            Refresh();
        }
    }

    private void OnAddExcluded(object sender, RoutedEventArgs e)
    {
        var added = false;
        foreach (var folder in (_options?.PickExcludedFolder ?? _options?.PickFolder)?.Invoke() ?? [])
        {
            if (_excluded.Any(f => f.Folder == folder))
                continue;
            _excluded.Add(Entry(folder));
            added = true;
        }
        if (added)
            Refresh();
    }

    private void OnRemoveExcluded(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is MediaFolder folder && _excluded.FirstOrDefault(f => f.Folder == folder) is { } entry)
        {
            _excluded.Remove(entry);
            Refresh();
        }
    }

    private void Refresh()
    {
        var value = Value;
        var error = _validate(value);
        var auto = _folders.Count == 0 && value.Name.Trim().Length > 0 ? _options?.AutoFolder?.Invoke(value.Name.Trim()) : null;
        ErrorText.Text = error ?? (value.Folders is { Count: > 0 } || auto is not null
            ? $"メディア別に「{value.Name.Trim()}」として並びます。"
            : "対象フォルダーがないので、まだ何も出ません。");
        ErrorText.Foreground = (System.Windows.Media.Brush)FindResource(error is null ? "Accent2Brush" : "DangerTextBrush");
        OkButton.IsEnabled = error is null;
        NoFolderText.Visibility = _folders.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        // 2026-12-17: 足すときは、フォルダーを選ばなくてよい（MediaShelf が作る）。例外として自分で選ぶこともできる
        if (_options?.AutoFolder is not null)
        {
            NoFolderText.Text = auto is null ? "フォルダーは MediaShelf が作ります" : $"MediaShelf が作ります：{auto}";
            NoFolderText.TextWrapping = TextWrapping.Wrap;
            NoFolderText.SetResourceReference(TextBlock.ForegroundProperty, "SubtleTextBrush");
            AddFolderButton.Content = _folders.Count == 0 ? "今あるフォルダーを使う…" : "＋ フォルダーを足す…";
        }
        // 除外は対象フォルダーがあるときだけ（選べないときは、すでにある除外だけ出す）
        ExcludedPanel.Visibility = _folders.Count > 0 || _excluded.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        AddExcludedButton.Visibility = _options is not null && _folders.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        DepthPanel.Visibility = FolderCheck.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        DepthExample.Text = DepthExampleOf((DepthBox.SelectedItem as Choice<int>)?.Value ?? FolderGrouping.Leaf);
        AdvancedSummary.Text = value.Grouping?.Describe() ?? "おまかせ";
    }

    private void OnDefaults(object sender, RoutedEventArgs e)
    {
        if (_defaults is not null)
            Show(_defaults);
    }

    private void OnCancel(object sender, RoutedEventArgs e) => Cancelled?.Invoke();

    private void OnOk(object sender, RoutedEventArgs e)
    {
        var value = Value;
        if (_validate(value) is null)
            Saved?.Invoke(value);
    }
}
