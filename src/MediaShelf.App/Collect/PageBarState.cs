using System.Text.Json;

namespace MediaShelf.App.Collect;

/// <summary>
/// サイトの画面の操作の段（URL の上）の中身。ページの overlay.js が送る（type: bar）。
/// 文字が空のボタンは出さない。ページから来た文字なので、長さを切り、型が違えば空にする。
/// </summary>
internal sealed record PageBarState(bool Visible, string Info, bool Done, string Item, string Bulk, string Confirm, int Selected, int Shown, bool Dim)
{
    public static PageBarState Parse(JsonElement root)
    {
        string Text(string name) => root.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? Cut(v.GetString() ?? "") : "";
        bool Flag(string name) => root.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.True;
        int Number(string name) => root.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out var n) ? Math.Max(0, n) : 0;
        return new(Flag("visible"), Text("info"), Flag("done"), Text("item"), Text("bulk"), Text("confirm"), Number("selected"), Number("shown"), Flag("dim"));
    }

    private static string Cut(string text) => text.Length > 60 ? text[..60] : text;
}
