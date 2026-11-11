using System.Windows.Media;
using CommunityToolkit.Mvvm.Input;
using MediaShelf.App.Services;
using MediaShelf.App.Views;

namespace MediaShelf.App.ViewModels;

/// <summary>アイコンの色の選択肢。Hex が null なら既定の色に戻す。SwatchHex はメニューの見本の色。</summary>
public sealed record TileColorChoice(string Key, string Name, string? Hex, string SwatchHex, bool IsSelected)
{
    public string Text => IsSelected ? $"{Name}（いま）" : Name;
}

/// <summary>
/// ライブラリのアイコンの色（v1.12.0。2026-11-10 ユーザー希望「ライブラリのアイコンの色は設定で選べるようにして」）。
/// 設定のメディアの行（と「すべて」）のパレットのボタンで選ぶ。キーはメディアの ID（名前を変えても色は変わらない）か「すべて」。
/// settings.json の TileColors に「#RRGGBB」で覚える。既定の色を選ぶと覚えた色を消す。
/// </summary>
public partial class ShellViewModel
{
    public const string AllTileKey = MediaHubLabel;

    /// <summary>2026-11-11 まで「メディア別」を「すべて」と呼んでいた。覚えた色を引き継ぐ。</summary>
    private const string OldAllTileKey = "すべて";

    private readonly Dictionary<string, string> _tileColors = [];

    private void LoadTileColors(ViewSettings view)
    {
        _tileColors.Clear();
        NavTiles.Chosen.Clear();
        foreach (var (stored, hex) in view.TileColors ?? [])
        {
            var key = stored == OldAllTileKey ? AllTileKey : stored;
            if (NavTiles.Parse(hex) is { } color)
            {
                _tileColors[key] = NavTiles.ToHex(color);
                NavTiles.Chosen[key] = color;
            }
        }
    }

    /// <summary>「すべて」の項目（設定の札の色を描き直すのに使う）。</summary>
    public NavItem? AllNavItem => _nav.FirstOrDefault(n => n.Label == AllTileKey);

    /// <summary>「すべて」の色のメニュー。</summary>
    public IReadOnlyList<TileColorChoice> AllColorChoices => TileColorChoicesFor(AllTileKey, NavTiles.DefaultColorOfScreen(AllTileKey));

    private IReadOnlyList<TileColorChoice> TileColorChoicesFor(string key, Color defaultColor)
    {
        var current = _tileColors.GetValueOrDefault(key);
        return
        [
            new(key, "既定の色", null, NavTiles.ToHex(defaultColor), current is null),
            .. NavTiles.Palette.Select(p => NavTiles.ToHex(p.Color)).Select((hex, i) =>
                new TileColorChoice(key, NavTiles.Palette[i].Name, hex, hex, current == hex)),
        ];
    }

    /// <summary>このメディア（か「すべて」）のアイコンの色。</summary>
    public string? TileColorOf(string key) => _tileColors.GetValueOrDefault(key);

    [RelayCommand]
    private void SetTileColor(TileColorChoice? choice)
    {
        if (choice is null)
            return;
        if (choice.Hex is { } hex && NavTiles.Parse(hex) is { } color)
        {
            _tileColors[choice.Key] = hex;
            NavTiles.Chosen[choice.Key] = color;
        }
        else
        {
            _tileColors.Remove(choice.Key);
            NavTiles.Chosen.Remove(choice.Key);
        }
        SaveSettings();
        // 札の色は変換で決まるので、項目を作り直して描き直す
        RefreshMediaRows();
        NavView?.Refresh();
        OnPropertyChanged(nameof(AllNavItem));
        OnPropertyChanged(nameof(AllColorChoices));
        if (IsHomePage)
            BuildHome();
        var name = choice.Key == AllTileKey ? AllTileKey : _media.FirstOrDefault(m => m.Id == choice.Key)?.Name ?? "メディア";
        StatusText = choice.Hex is null ? $"「{name}」のアイコンを既定の色に戻しました" : $"「{name}」のアイコンを{choice.Name}にしました";
    }
}
