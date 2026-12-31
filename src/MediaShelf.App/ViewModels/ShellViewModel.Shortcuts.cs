using System.Text;
using System.Windows.Input;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace MediaShelf.App.ViewModels;

// ---- 設定の「キーボード」（2026-12-16 ユーザー希望「キーボードショートカットの設定を見たい」）: 一覧・検索と、キーの変更 ----
public sealed partial class ShellViewModel
{
    public const string KeyboardSection = "キーボード";

    /// <summary>キーの割り当て（分けた窓も同じものを使う）。</summary>
    public KeyMap KeyMap { get; private set; } = new();

    /// <summary>一覧の絞り込み（操作の名前かキー）。</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShortcutGroups))]
    public partial string ShortcutSearch { get; set; } = "";

    /// <summary>一覧の上に出す知らせ（新しいキーを待っている・ほかの操作から外した）。</summary>
    [ObservableProperty]
    public partial string ShortcutNote { get; set; } = "";

    private List<ShortcutRow> _shortcutRows = [];

    public IReadOnlyList<ShortcutRow> ShortcutRows
    {
        get
        {
            var words = SearchWords(ShortcutSearch);
            var found = KeyMap.All.Where(s => MatchesAll($"{s.Group} {s.Text} {KeysText(s)}", words)).ToList();
            _shortcutRows = [.. found.Select(s => new ShortcutRow(s))];
            RefreshShortcutRows();
            return _shortcutRows;
        }
    }

    /// <summary>まとまりごとに分けた一覧（設定の「キーボード」に出す）。</summary>
    public IReadOnlyList<ShortcutGroup> ShortcutGroups => [.. ShortcutRows.GroupBy(r => r.Group).Select(g => new ShortcutGroup(g.Key, [.. g]))];

    private string KeysText(Shortcut shortcut) => shortcut.CanChange ? KeyMap.Of(shortcut)?.ToString() ?? "なし" : shortcut.Keys;

    private void RefreshShortcutRows()
    {
        foreach (var row in _shortcutRows)
        {
            row.Keys = KeysText(row.Shortcut);
            row.IsChanged = KeyMap.IsChanged(row.Shortcut.Id);
            row.IsRecording = false;
        }
    }

    /// <summary>行のキーを押した: 次に押したキーを割り当てる。もう一度押すとやめる。</summary>
    [RelayCommand]
    private void RecordShortcut(ShortcutRow? row)
    {
        if (row is not { CanChange: true })
            return;
        var start = !row.IsRecording;
        RefreshShortcutRows();
        row.IsRecording = start;
        ShortcutNote = start ? $"「{row.Text}」の新しいキーを押してください。Esc でやめます。Delete だけを押すと、キーを外します" : "";
    }

    /// <summary>新しいキーを待っている行があれば、押したキーを受け取る（true なら、ほかの操作に使わない）。</summary>
    public bool TakeRecordedKey(KeyChord pressed)
    {
        if (!IsSettingsPage || _shortcutRows.FirstOrDefault(r => r.IsRecording) is not { } row)
            return false;
        if (pressed.IsModifierOnly)
            return true;
        if (pressed == new KeyChord(ModifierKeys.None, Key.Escape))
        {
            ShortcutNote = "";
            RefreshShortcutRows();
            return true;
        }
        var clear = pressed == new KeyChord(ModifierKeys.None, Key.Delete) && row.Shortcut.Default != pressed;
        if (!clear && !pressed.IsUsable)
        {
            ShortcutNote = "文字のキーは、Ctrl か Alt と一緒に押してください。Esc でやめます";
            return true;
        }
        ChangeShortcut(row, clear ? null : pressed);
        return true;
    }

    /// <summary>文の終わりに付ける「（今のキー）」。キーを外していれば何も付けない。</summary>
    private string KeyNote(string id) => KeyMap.KeysOf(id) is { Length: > 0 } keys ? $"（{keys}）" : "";

    /// <summary>決まったキーに戻す。</summary>
    [RelayCommand]
    private void ResetShortcut(ShortcutRow? row)
    {
        if (row is { CanChange: true })
            ChangeShortcut(row, row.Shortcut.Default);
    }

    private void ChangeShortcut(ShortcutRow row, KeyChord? keys)
    {
        var taken = KeyMap.Set(row.Shortcut, keys);
        OnPropertyChanged(nameof(SidebarToggleText));
        OnPropertyChanged(nameof(SearchHint));
        ShortcutNote = taken is null ? "" : $"{keys} は「{taken.Text}」に使っていたので、そちらのキーを外しました";
        RefreshShortcutRows();
        SaveSettings();
    }

    /// <summary>F1: 設定の「キーボード」を開く。</summary>
    [RelayCommand]
    private void ShowShortcuts() => ShowSettings(KeyboardSection);

    /// <summary>設定の節か、その中のまとまり（<see cref="SettingsPlaces"/>）を開く。</summary>
    internal void ShowSettings(string section)
    {
        SelectedNav = _nav.First(n => n.IsSettings);
        SelectSettingsSection(section);
    }

    /// <summary>探す言葉（全角・大文字の違いは見ない）。</summary>
    private static string[] SearchWords(string? text) => Folded(text ?? "").Split(' ', StringSplitOptions.RemoveEmptyEntries);

    private static bool MatchesAll(string text, string[] words)
    {
        if (words.Length == 0)
            return true;
        var folded = Folded(text);
        return words.All(folded.Contains);
    }

    private static string Folded(string text) => Core.Catalog.UnicodeForm.Nfkc(text).ToLowerInvariant();
}
