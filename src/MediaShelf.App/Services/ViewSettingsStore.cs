using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace MediaShelf.App.Services;

/// <summary>カードの大きさ（エクスプローラーの大・中・小アイコンに相当）。</summary>
public enum CardSize { Small, Medium, Large }

/// <summary>一覧のグループ化の基準。</summary>
public enum GroupBy { None, Kind, Folder, Root }

/// <summary>一覧の表示設定。次回起動時も引き継ぐ。</summary>
public sealed record ViewSettings(CardSize CardSize = CardSize.Medium, GroupBy GroupBy = GroupBy.None, bool IsGridView = true);

/// <summary>表示設定を JSON ファイルに保存する。読めない・壊れている場合は既定値を使う。</summary>
public sealed class ViewSettingsStore(string path)
{
    private static readonly JsonSerializerOptions Options = new()
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() },
    };

    public ViewSettings Load()
    {
        try
        {
            return File.Exists(path) ? JsonSerializer.Deserialize<ViewSettings>(File.ReadAllText(path), Options) ?? new() : new();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return new();
        }
    }

    /// <summary>一時ファイルに書いてから置き換える（書き込み途中で壊さない）。失敗しても例外にしない。</summary>
    public void Save(ViewSettings settings)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            var temp = path + ".tmp";
            File.WriteAllText(temp, JsonSerializer.Serialize(settings, Options));
            File.Move(temp, path, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }
}
