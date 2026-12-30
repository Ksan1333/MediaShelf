using System.Windows.Input;
using CommunityToolkit.Mvvm.ComponentModel;

namespace MediaShelf.App.ViewModels;

/// <summary>キーの組み合わせ（Ctrl+Shift+N など）。</summary>
public readonly record struct KeyChord(ModifierKeys Modifiers, Key Key)
{
    private static readonly (ModifierKeys Modifier, string Name)[] Names =
        [(ModifierKeys.Control, "Ctrl"), (ModifierKeys.Alt, "Alt"), (ModifierKeys.Shift, "Shift"), (ModifierKeys.Windows, "Win")];

    private static readonly Dictionary<Key, string> KeyNames = new()
    {
        [Key.Left] = "←", [Key.Right] = "→", [Key.Up] = "↑", [Key.Down] = "↓", [Key.Back] = "Backspace", [Key.Return] = "Enter", [Key.Escape] = "Esc",
        [Key.PageUp] = "PageUp", [Key.PageDown] = "PageDown", [Key.OemPlus] = "＋", [Key.OemMinus] = "-", [Key.OemComma] = ",", [Key.OemPeriod] = ".",
        [Key.D0] = "0", [Key.D1] = "1", [Key.D2] = "2", [Key.D3] = "3", [Key.D4] = "4", [Key.D5] = "5", [Key.D6] = "6", [Key.D7] = "7", [Key.D8] = "8", [Key.D9] = "9",
    };

    public override string ToString()
    {
        var modifiers = Modifiers;
        return string.Join("+", [.. Names.Where(n => modifiers.HasFlag(n.Modifier)).Select(n => n.Name), KeyNames.GetValueOrDefault(Key, Key.ToString())]);
    }

    public static KeyChord? Parse(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return null;
        var modifiers = ModifierKeys.None;
        var parts = text.Split('+', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 0)
            return null;
        foreach (var part in parts[..^1])
        {
            var found = Names.FirstOrDefault(n => n.Name.Equals(part, StringComparison.OrdinalIgnoreCase));
            if (found.Name is null)
                return null;
            modifiers |= found.Modifier;
        }
        var last = parts[^1];
        foreach (var (named, name) in KeyNames)
            if (name.Equals(last, StringComparison.OrdinalIgnoreCase))
                return new(modifiers, named);
        return !char.IsAsciiDigit(last[0]) && Enum.TryParse(last, ignoreCase: true, out Key key) && Enum.IsDefined(key) && key != Key.None ? new(modifiers, key) : null;
    }

    /// <summary>押し始めの Ctrl・Shift・Alt・Win だけ（組み合わせの途中）。</summary>
    public bool IsModifierOnly => Key is Key.LeftCtrl or Key.RightCtrl or Key.LeftShift or Key.RightShift or Key.LeftAlt or Key.RightAlt or Key.LWin or Key.RWin;

    /// <summary>割り当ててよいか: 文字を打つキーは Ctrl か Alt と一緒に（検索欄に打てなくなるため）。ファンクションキーなどは 1 つでもよい。</summary>
    public bool IsUsable => !IsModifierOnly
        && Key is not (Key.None or Key.System or Key.ImeProcessed or Key.DeadCharProcessed or Key.Escape or Key.Return)
        && !Modifiers.HasFlag(ModifierKeys.Windows)
        && ((Modifiers & (ModifierKeys.Control | ModifierKeys.Alt)) != 0 || Key is (>= Key.F1 and <= Key.F24) or Key.Delete or Key.Insert or Key.Pause);
}

/// <summary>操作 1 つとそのキー。CanChange が false のものは一覧に見せるだけ（ビューア・プレイヤーの中のキーなど）。</summary>
public sealed record Shortcut(string Id, string Group, string Text, string Keys, bool CanChange = true)
{
    public KeyChord? Default { get; } = CanChange ? KeyChord.Parse(Keys) : null;
}

/// <summary>
/// キーボードの操作の一覧と、変えた割り当て（2026-12-16 ユーザー希望「キーボードショートカットの設定を見たい」）。
/// 操作の中身は ShellView.HandleKey が決まったキーで持っているので、変えたキーはここで決まったキーに読み替える（<see cref="Translate"/>）。
/// </summary>
public sealed class KeyMap
{
    private static Shortcut Fixed(string group, string text, string keys) => new($"{group}/{text}", group, text, keys, CanChange: false);

    public static IReadOnlyList<Shortcut> All { get; } =
    [
        new("tab.new", "タブ", "新しいタブ", "Ctrl+T"),
        new("tab.close", "タブ", "タブを閉じる", "Ctrl+W"),
        new("tab.next", "タブ", "次のタブ", "Ctrl+Tab"),
        new("tab.previous", "タブ", "前のタブ", "Ctrl+Shift+Tab"),
        new("go.path", "移る", "場所を入力して開く", "Ctrl+L"),
        new("go.command", "移る", "操作を探す", "Ctrl+Shift+P"),
        new("go.search", "移る", "この画面で検索", "Ctrl+F"),
        new("go.back", "移る", "戻る", "Alt+←"),
        new("go.forward", "移る", "進む", "Alt+→"),
        new("go.up", "移る", "上のフォルダーへ（Backspace でも）", "Alt+↑"),
        new("go.reload", "移る", "最新の状態にする", "F5"),
        new("view.sidebar", "表示", "サイドバーを閉じる・開く", "Ctrl+B"),
        new("view.details", "表示", "詳細ペインを出す・しまう", "Alt+Shift+P"),
        new("view.keys", "表示", "キーボードの操作の一覧", "F1"),
        new("file.all", "ファイル", "すべて選ぶ", "Ctrl+A"),
        new("file.cut", "ファイル", "切り取り", "Ctrl+X"),
        new("file.copy", "ファイル", "コピー", "Ctrl+C"),
        new("file.paste", "ファイル", "貼り付け", "Ctrl+V"),
        new("file.new-folder", "ファイル", "新しいフォルダー", "Ctrl+Shift+N"),
        new("file.rename", "ファイル", "名前を変える（2 つ以上選んでいれば、まとめて）", "F2"),
        new("file.delete", "ファイル", "ごみ箱へ移す", "Delete"),
        new("file.copy-path", "ファイル", "パスをコピー", "Ctrl+Shift+C"),
        new("file.properties", "ファイル", "プロパティ", "Alt+Enter"),
        new("file.undo", "ファイル", "元に戻す", "Ctrl+Z"),
        Fixed("一覧", "選ぶ項目を動かす", "← → ↑ ↓・Home・End・PageUp・PageDown"),
        Fixed("一覧", "続けて選ぶ", "Shift と矢印"),
        Fixed("一覧", "その名前で始まる項目へ飛ぶ", "文字を打つ"),
        Fixed("一覧", "開く", "Enter"),
        Fixed("一覧", "開かずに大きく見る（矢印で前後。もう一度押すか Esc で閉じる）", "Space"),
        Fixed("新着の整理", "タグを付ける", "T"),
        Fixed("新着の整理", "年齢区分を決める", "R"),
        Fixed("マンガ・画像", "ページを送る（綴じの向きに合わせる）", "← →"),
        Fixed("マンガ・画像", "次のページ", "Space・PageDown・↓"),
        Fixed("マンガ・画像", "前のページ", "PageUp・↑・Backspace"),
        Fixed("マンガ・画像", "最初・最後のページ", "Home・End"),
        Fixed("マンガ・画像", "前後の巻", "Ctrl と ← →"),
        Fixed("マンガ・画像", "拡大・縮小・画面に合わせる", "Ctrl と ＋・-・0"),
        Fixed("マンガ・画像", "回転・スライドショー", "R・S"),
        Fixed("マンガ・画像", "しおり（設定で入れたとき）", "B"),
        Fixed("動画・音声", "再生・一時停止", "Space・K"),
        Fixed("動画・音声", "戻す・進める", "← →"),
        Fixed("動画・音声", "前・次の作品", "Ctrl と ← →"),
        Fixed("動画・音声", "音量・消音", "↑ ↓・M"),
        Fixed("動画・音声", "遅く・速く", "[・]"),
        Fixed("動画・音声", "前・次の章", "PageUp・PageDown"),
        Fixed("見ているとき", "生成した画像に★を付ける・外す（設定で入れれば、作品にも 5 まで）", "1〜6・0"),
        Fixed("見ているとき", "情報の欄・タグ", "I・T"),
        Fixed("見ているとき", "編集（画像・動画・GIF）", "E"),
        Fixed("見ているとき", "全画面", "F11（動画は F でも）"),
        Fixed("見ているとき", "閉じる", "Esc"),
        Fixed("編集の画面", "再生・一時停止", "Space"),
        Fixed("編集の画面", "1 コマずつ動かす", "← →"),
        Fixed("編集の画面", "1 秒ずつ動かす（動画）", "Shift と ← →"),
        Fixed("編集の画面", "ここから・ここまで（動画）", "I・O"),
        Fixed("編集の画面", "1 つ戻す・保存・やめる", "Ctrl+Z・Ctrl+S・Esc"),
    ];

    /// <summary>変えた割り当て（操作の Id → キー。null は「なし」）。</summary>
    private readonly Dictionary<string, KeyChord?> _changed = [];

    public KeyMap(IReadOnlyDictionary<string, string>? saved = null)
    {
        foreach (var (id, keys) in saved ?? new Dictionary<string, string>())
            if (All.Any(s => s.CanChange && s.Id == id) && (keys.Length == 0 || KeyChord.Parse(keys) is not null))
                _changed[id] = KeyChord.Parse(keys);
    }

    /// <summary>設定ファイルに書く形（変えていなければ null。「なし」は空の文字）。</summary>
    public Dictionary<string, string>? Save() => _changed.Count == 0 ? null : _changed.ToDictionary(c => c.Key, c => c.Value?.ToString() ?? "");

    public bool IsChanged(string id) => _changed.ContainsKey(id);

    public KeyChord? Of(Shortcut shortcut) => _changed.TryGetValue(shortcut.Id, out var keys) ? keys : shortcut.Default;

    /// <summary>操作の今のキー（外していれば空の文字）。メニューとツールチップに書く。</summary>
    public string KeysOf(string id) => Of(All.First(s => s.Id == id))?.ToString() ?? "";

    /// <summary>キーを割り当てる（null は「なし」）。同じキーを使っていた操作は「なし」になる（その操作を返す）。</summary>
    public Shortcut? Set(Shortcut shortcut, KeyChord? keys)
    {
        var taken = keys is null ? null : All.FirstOrDefault(s => s.CanChange && s.Id != shortcut.Id && Of(s) == keys);
        if (taken is not null)
            _changed[taken.Id] = null;
        if (keys == shortcut.Default)
            _changed.Remove(shortcut.Id);
        else
            _changed[shortcut.Id] = keys;
        return taken;
    }

    /// <summary>押したキーを、その操作の決まったキーに読み替える。割り当てを変えたので何もしないキーなら null。</summary>
    public KeyChord? Translate(KeyChord pressed)
    {
        if (_changed.Count == 0)
            return pressed;
        foreach (var shortcut in All)
            if (shortcut.Default is not null && Of(shortcut) == pressed)
                return shortcut.Default;
        return All.Any(s => s.Default == pressed) ? null : pressed;
    }
}

/// <summary>設定の「キーボード」の 1 行。</summary>
public sealed partial class ShortcutRow(Shortcut shortcut) : ObservableObject
{
    public Shortcut Shortcut { get; } = shortcut;

    public string Text => Shortcut.Text;

    public string Group => Shortcut.Group;

    public bool CanChange => Shortcut.CanChange;

    [ObservableProperty]
    public partial string Keys { get; set; } = "";

    [ObservableProperty]
    public partial bool IsChanged { get; set; }

    /// <summary>新しいキーを待っている。</summary>
    [ObservableProperty]
    public partial bool IsRecording { get; set; }
}

/// <summary>設定の「キーボード」の 1 まとまり。</summary>
public sealed record ShortcutGroup(string Name, IReadOnlyList<ShortcutRow> Rows);
