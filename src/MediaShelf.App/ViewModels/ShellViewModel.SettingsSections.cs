using CommunityToolkit.Mvvm.ComponentModel;

namespace MediaShelf.App.ViewModels;

// 設定の節（v0.65.0 はタブ。2026-11-04 ユーザー希望「スクロール操作をしなくていいようにタブで設定間を移動したい」）。
// v1.0.2: タブをやめて 1 ページにし、左に目次を置く（2026-11-06 ユーザー選択「1 ページにする」）。
// 目次で選ぶとその節へスクロールし、スクロールすると目次の印がいま見ている節に動く（画面側。ShellView.Settings.cs）。
public sealed partial class ShellViewModel
{
    /// <summary>設定の節の名前（ページの上からの並び）。</summary>
    public static IReadOnlyList<string> SettingsSections { get; } = ["メディア", "新着の整理", "表示", "タグ", "削除", "集める", "その他"];

    /// <summary>目次で選んでいる節（いま見ている節）。</summary>
    [ObservableProperty]
    public partial string SettingsSection { get; set; } = "メディア";

    partial void OnSettingsSectionChanged(string value)
    {
        if (!SettingsSections.Contains(value))
            SettingsSection = SettingsSections[0];
    }
}
