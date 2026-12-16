using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace MediaShelf.App.ViewModels;

// 設定の節（v0.65.0 はタブ。2026-11-04 ユーザー希望「スクロール操作をしなくていいようにタブで設定間を移動したい」）。
// v1.0.2: タブをやめて 1 ページにし、左に目次を置く（2026-11-06 ユーザー選択「1 ページにする」）。
// 目次で選ぶとその節へスクロールし、スクロールすると目次の印がいま見ている節に動く（画面側。ShellView.Settings.cs）。
// 2026-11-15 ユーザー希望「設定画面もほかの画面と統一して」: 目次をほかの画面と同じ左のツリー（SideTreeNode）にし、上に帯（設定 › 節）を出す。
public sealed partial class ShellViewModel
{
    /// <summary>設定の節の名前（ページの上からの並び）。</summary>
    public static IReadOnlyList<string> SettingsSections { get; } = ["メディア", "新着の整理", "表示", KeyboardSection, "タグ", "削除", "集める", "データ", "その他"];

    /// <summary>目次で選んでいる節（いま見ている節）。</summary>
    [ObservableProperty]
    public partial string SettingsSection { get; set; } = "メディア";

    partial void OnSettingsSectionChanged(string value)
    {
        if (!SettingsSections.Contains(value))
        {
            SettingsSection = SettingsSections[0];
            return;
        }
        foreach (var node in _settingsTree ?? [])
            node.IsSelected = node.Key == value;
    }

    /// <summary>ツリー・帯で節を選んだ（同じ節をもう一度選んでも、その節の頭へ送る）。</summary>
    public event Action<string>? SettingsSectionRequested;

    private IReadOnlyList<SideTreeNode>? _settingsTree;

    /// <summary>設定の左のツリー（節ごとに 1 行。選んだ印は SettingsSection に合わせる）。</summary>
    public IReadOnlyList<SideTreeNode> SettingsTree => _settingsTree ??= SettingsSections
        .Select(section => new SideTreeNode(SideNodeKind.Group, section, section, toolTip: $"「{section}」の設定へ")
        {
            Glyph = SettingsGlyph(section),
            IsSelected = section == SettingsSection,
        })
        .ToList();

    private static string SettingsGlyph(string section) => section switch
    {
        "メディア" => "",
        "新着の整理" => "",
        "表示" => "",
        KeyboardSection => "\uE765",
        "タグ" => "",
        "削除" => "",
        "集める" => "",
        "データ" => "",
        _ => "",
    };

    [RelayCommand]
    private void SelectSettingsSection(string? section)
    {
        if (section is null || !SettingsSections.Contains(section))
            return;
        SettingsSection = section;
        SettingsSectionRequested?.Invoke(section);
    }
}
