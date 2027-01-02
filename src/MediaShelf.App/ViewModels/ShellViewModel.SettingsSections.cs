using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace MediaShelf.App.ViewModels;

// 設定の節（v0.65.0 はタブ。v1.0.2 からは 1 ページにつないで、左の目次でスクロールしていた）。
// 2026-11-15 ユーザー希望「設定画面もほかの画面と統一して」: 目次をほかの画面と同じ左のツリー（SideTreeNode）にし、上に帯（設定 › 節）を出す。
// 2026-12-16 ユーザー「設定画面が見にくいように思うがどうか？」「設定は直して」: 9 つの節を 6 つにまとめ、選んだものだけを出す。
// 上の検索欄に言葉を入れると、全部の節から当たった項目だけを並べる（画面側。ShellView.Settings.cs）。
public sealed partial class ShellViewModel
{
    public const string FeatureSettings = "機能";
    public const string CollectSettings = "集める";
    public const string ExtensionSettings = "Chrome の拡張機能";
    private const string LibrarySettings = "ライブラリ"; // 2027-01-02: 前は「メディア」
    private const string WindowsSettings = "Windows との連携";
    private const string DataSettings = "データと削除";

    /// <summary>設定の節の名前（左のツリーの並び）。</summary>
    public static IReadOnlyList<string> SettingsSections { get; } = [FeatureSettings, LibrarySettings, "表示", KeyboardSection, CollectSettings, CreateSection, WindowsSettings, DataSettings];

    /// <summary>節の中のまとまりの名前と、その節（Ctrl+K の候補・タグの一覧からの戻り先）。</summary>
    public static IReadOnlyDictionary<string, string> SettingsPlaces { get; } = new Dictionary<string, string>
    {
        ["新着の整理"] = LibrarySettings,
        ["タグ"] = LibrarySettings,
        ["削除"] = DataSettings,
        [ExtensionSettings] = CollectSettings,
        [LookupSettings] = LibrarySettings,
    };

    /// <summary>「作品の情報を自動で調べる」のまとまり。</summary>
    public const string LookupSettings = "作品の情報を自動で調べる";

    /// <summary>「裏の作業」の調べものの「設定」。</summary>
    [RelayCommand]
    private void OpenLookupSettings() => ShowSettings(LookupSettings);

    /// <summary>いま出している節。</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(SettingsCrumbText))]
    public partial string SettingsSection { get; set; } = FeatureSettings;

    partial void OnSettingsSectionChanged(string value)
    {
        if (!SettingsSections.Contains(value))
        {
            SettingsSection = SettingsSections[0];
            return;
        }
        SettingsSearch = "";
        MarkSettingsTree();
    }

    /// <summary>上の検索欄の言葉。入っている間は、節に分けずに当たった項目だけを出す。</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(SettingsCrumbText), nameof(IsSearchingSettings))]
    public partial string SettingsSearch { get; set; } = "";

    partial void OnSettingsSearchChanged(string value) => MarkSettingsTree();

    public bool IsSearchingSettings => !string.IsNullOrWhiteSpace(SettingsSearch);

    /// <summary>上の帯の「設定 ›」の次。</summary>
    public string SettingsCrumbText => IsSearchingSettings ? $"「{SettingsSearch.Trim()}」の検索" : SettingsSection;

    /// <summary>文に、検索欄の言葉が全部入っているか（検索していなければ null）。</summary>
    public Func<string, bool>? SettingsMatcher()
    {
        if (!IsSearchingSettings)
            return null;
        var words = SearchWords(SettingsSearch);
        return text => MatchesAll(text, words);
    }

    /// <summary>ツリー・帯・ほかの画面から、節か、その中のまとまり（<see cref="SettingsPlaces"/>）を選んだ。同じ節をもう一度選んでも、頭へ送る。</summary>
    public event Action<string>? SettingsSectionRequested;

    private IReadOnlyList<SideTreeNode>? _settingsTree;

    /// <summary>設定の左のツリー（節ごとに 1 行。選んだ印は SettingsSection に合わせる）。</summary>
    public IReadOnlyList<SideTreeNode> SettingsTree => _settingsTree ??= SettingsSections
        .Where(section => !HidesSettings(section))
        .Select(section => new SideTreeNode(SideNodeKind.Group, section, section, toolTip: $"「{section}」の設定へ")
        {
            Glyph = SettingsGlyph(section),
            IsSelected = section == SettingsSection && !IsSearchingSettings,
        })
        .ToList();

    /// <summary>切った機能の節は出さない（2027-01-02: 「集める」も。持っている作品を調べるものは「ライブラリ」の節へ移した）。</summary>
    internal bool HidesSettings(string section) => section switch
    {
        CollectSettings => !IsFeatureOn(Core.Features.Feature.Collect),
        CreateSection => !IsFeatureOn(Core.Features.Feature.Create),
        _ => false,
    };

    private void MarkSettingsTree()
    {
        foreach (var node in _settingsTree ?? [])
            node.IsSelected = node.Key == SettingsSection && !IsSearchingSettings;
    }

    private static string SettingsGlyph(string section) => section switch
    {
        FeatureSettings => "\uE71D",
        LibrarySettings => "\uE8B7",
        "表示" => "\uE890",
        KeyboardSection => "\uE765",
        CollectSettings => "\uE896",
        CreateSection => "\uE790",
        WindowsSettings => "\uE770",
        DataSettings => "\uEDA2",
        _ => "\uE713",
    };

    [RelayCommand]
    private void SelectSettingsSection(string? place)
    {
        if (place is null || (SettingsSections.Contains(place) ? place : SettingsPlaces.GetValueOrDefault(place)) is not { } section)
            return;
        if (HidesSettings(section))
            (place, section) = (FeatureSettings, FeatureSettings); // 切った機能の節は出さない
        SettingsSearch = "";
        SettingsSection = section;
        SettingsSectionRequested?.Invoke(place);
    }
}
