using System.Windows;
using System.Windows.Controls;
using MediaShelf.App.ViewModels;

namespace MediaShelf.App.Views;

/// <summary>
/// 曲（話）の一覧のメニュー。フォルダーが 2 つ以上あれば、フォルダーごとに見出しを付けて分ける
/// （SEあり / SEなし などを同じ並びに混ぜない。2026-10-29 ユーザー希望）。
/// </summary>
internal static class TrackMenu
{
    public static IEnumerable<MenuItem> Build(PlayerViewModel player)
    {
        var grouped = player.Items.Select(i => i.Group).Distinct(StringComparer.Ordinal).Skip(1).Any();
        string? group = null;
        for (var i = 0; i < player.Items.Count; i++)
        {
            var item = player.Items[i];
            if (grouped && item.Group != group)
            {
                group = item.Group;
                // 見出し（押せない）
                yield return new MenuItem
                {
                    Header = group.Length == 0 ? "（直下）" : group,
                    IsEnabled = false,
                    FontWeight = FontWeights.SemiBold,
                    Icon = new TextBlock { Text = "", FontFamily = new System.Windows.Media.FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets") },
                };
            }
            yield return new MenuItem
            {
                Header = $"{i + 1}. {(grouped ? item.Name : item.Title)}",
                IsChecked = i == player.Index,
                Command = player.PlayItemCommand,
                CommandParameter = item,
                Padding = grouped ? new Thickness(18, 0, 0, 0) : default,
            };
        }
    }
}
