using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using MediaShelf.App.ViewModels;
using MediaShelf.Collecting;
using Microsoft.Win32;

namespace MediaShelf.App.Collect;

/// <summary>
/// サイトの画面で「入れるメディア」を選ぶメニュー（2026-12-17 ユーザー希望「設定画面にいって設定するのではなく、メディア画面やサイト画面で設定できると楽」）。
/// おまかせ・メディア・別のフォルダー（例外）から選ぶ。
/// </summary>
internal static class SavePlaceMenu
{
    /// <summary>サイトの画面に並べる提供元。DLsite は作品の種類ごと。</summary>
    public static IReadOnlyList<string> SourcesOf(string source) => source == Sources.Dlsite
        ? [Sources.Dlsite, Dlsite.SettingSource(Dlsite.Manga), Dlsite.SettingSource(Dlsite.Video)]
        : [Sources.ItemsOf(source)];

    /// <summary>「保存先：〇〇」の段（2026-12-17 ユーザー「メディアの存在をあまり意識させたくない」: 「入れるメディア」とは言わない）。</summary>
    public static MenuItem Create(ShellViewModel shell, Store store, string source, Action<string> status, Action changed, Func<Window?> owner)
    {
        var kind = source == Sources.Dlsite ? "（音声・その他）" : source == Dlsite.SettingSource(Dlsite.Manga) ? "（マンガ・CG）"
            : source == Dlsite.SettingSource(Dlsite.Video) ? "（動画）" : "";
        var now = shell.DescribeSavePlace(store, source);
        var item = new MenuItem
        {
            Header = Escape($"保存先{kind}：{(now.Length > 0 ? CollectView.Shorten(now) : "まだありません")}"),
            ToolTip = FileNames.ResolveFolder(store, source),
        };
        Fill(item.Items, shell, store, source, status, changed, owner);
        return item;
    }

    /// <summary>ボタンの下に、選ぶものだけのメニューを出す。</summary>
    public static void Open(ShellViewModel shell, Store store, string source, Action<string> status, Action changed, FrameworkElement target)
    {
        var menu = new ContextMenu { PlacementTarget = target, Placement = PlacementMode.Bottom };
        if (target.TryFindResource("DarkContextMenu") is Style style)
            menu.Style = style;
        Fill(menu.Items, shell, store, source, status, changed, () => Window.GetWindow(target));
        menu.IsOpen = true;
    }

    private static void Fill(ItemCollection items, ShellViewModel shell, Store store, string source, Action<string> status, Action changed, Func<Window?> owner)
    {
        var folder = store.GetSetting(SettingKeys.SaveFolderFor(source));
        var chosen = store.GetSetting(SettingKeys.SaveMediaFor(source));
        var follows = ShellViewModel.FollowsDlsite(store, source);
        var common = folder is null && chosen is null && !follows ? store.GetSetting(SettingKeys.SaveFolder) : null;
        void Add(string text, string? mediaId, bool isChecked)
        {
            var item = new MenuItem { Header = Escape(text), IsChecked = isChecked };
            item.Click += async (_, _) =>
            {
                await shell.SetSaveMediaAsync(store, source, mediaId);
                changed();
            };
            items.Add(item);
        }
        if (follows)
            items.Add(new MenuItem { Header = "DLsite と同じ", IsChecked = true });
        var automatic = !follows && common is null && chosen is null or SettingKeys.AutoMedia;
        Add(source == Sources.Booth ? "おまかせ（中身に合うメディア）" : shell.AutoSaveMedia(source) is { } auto ? $"おまかせ（{auto.Name}）" : "おまかせ", null, folder is null && automatic);
        foreach (var media in shell.SaveMediaChoices)
            Add(media.Name, media.MediaId, folder is null && media.MediaId == chosen);
        items.Add(new Separator());
        var pick = new MenuItem
        {
            Header = Escape((folder ?? common) is { } now ? $"別のフォルダーを指定（今は {CollectView.Shorten(now)}）…" : "別のフォルダーを指定…"),
            IsChecked = (folder ?? common) is not null,
        };
        pick.Click += (_, _) =>
        {
            if (PickFolder(owner(), store, source, status))
                changed();
        };
        items.Add(pick);
    }

    /// <summary>例外として、入れるフォルダーを自分で選ぶ。選んだら true。</summary>
    public static bool PickFolder(Window? owner, Store store, string source, Action<string> status)
    {
        var name = ShellViewModel.SaveSources.FirstOrDefault(s => s.Source == source).Name ?? Sources.DisplayName(source);
        var dialog = new OpenFolderDialog { Title = $"{name} で保存したものを入れるフォルダーを選ぶ" };
        if (FileNames.ResolveFolder(store, source) is { } current && Directory.Exists(current))
            dialog.InitialDirectory = current;
        if ((owner is null ? dialog.ShowDialog() : dialog.ShowDialog(owner)) != true)
            return false;
        store.SetSetting(SettingKeys.SaveFolderFor(source), dialog.FolderName);
        status($"{name} で保存したものは「{dialog.FolderName}」に入れます");
        return true;
    }

    private static string Escape(string text) => text.Replace("_", "__");
}
