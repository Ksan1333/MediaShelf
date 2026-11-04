using CommunityToolkit.Mvvm.ComponentModel;

namespace MediaShelf.App.ViewModels;

// 設定のタブ（v0.65.0。2026-11-04 ユーザー希望「スクロール操作をしなくていいようにタブで設定間を移動したい」）。
// カードを縦に 11 枚並べていたのを、メディア／受信箱／バックアップと削除／表示／タグ／その他 の 6 つのタブに分ける（どのタブも 1280×800 でほぼスクロールせずに収まる分け方）。
public sealed partial class ShellViewModel
{
    /// <summary>設定のタブの名前（並び順）。</summary>
    public static IReadOnlyList<string> SettingsTabs { get; } = ["メディア", "受信箱", "バックアップと削除", "表示", "タグ", "その他"];

    /// <summary>開いている設定のタブ。</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsSettingsMediaTab), nameof(IsSettingsInboxTab), nameof(IsSettingsBackupTab), nameof(IsSettingsViewTab), nameof(IsSettingsTagTab), nameof(IsSettingsOtherTab))]
    public partial string SettingsTab { get; set; } = "メディア";

    partial void OnSettingsTabChanged(string value)
    {
        if (!SettingsTabs.Contains(value))
            SettingsTab = SettingsTabs[0];
    }

    public bool IsSettingsMediaTab => SettingsTab == "メディア";

    public bool IsSettingsInboxTab => SettingsTab == "受信箱";

    public bool IsSettingsBackupTab => SettingsTab == "バックアップと削除";

    public bool IsSettingsViewTab => SettingsTab == "表示";

    public bool IsSettingsTagTab => SettingsTab == "タグ";

    public bool IsSettingsOtherTab => SettingsTab == "その他";
}
