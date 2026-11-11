using System.Text.Json;

namespace MediaShelf.Collecting;

/// <summary>試作版の settings.json（Archive / Playlists / Reviewed）を新しいデータベースへ一度だけ移す。元ファイルは残す。</summary>
public static class LegacyMigration
{
    public static string? Run(Store store, string legacyPath)
    {
        if (store.GetSetting(SettingKeys.LegacyMigrated) != null || !File.Exists(legacyPath)) return null;
        string? archive = null, playlists = null;
        var reviewed = new List<string>();
        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(legacyPath));
            var root = doc.RootElement;
            if (root.TryGetProperty("Archive", out var a) && a.ValueKind == JsonValueKind.String) archive = a.GetString();
            if (root.TryGetProperty("Playlists", out var p) && p.ValueKind == JsonValueKind.String) playlists = p.GetString();
            if (root.TryGetProperty("Reviewed", out var r) && r.ValueKind == JsonValueKind.Array)
                foreach (var e in r.EnumerateArray())
                    if (e.GetString() is { } id && Sources.IsValidId(Sources.Rule34Video, id)) reviewed.Add(id);
        }
        catch (JsonException)
        {
            return "旧設定（settings.json）を読み込めなかったため、移行していません。元のファイルはそのまま残しています。";
        }

        if (!string.IsNullOrWhiteSpace(archive) && store.GetSetting(SettingKeys.ArchivePath) == null)
            store.SetSetting(SettingKeys.ArchivePath, archive);

        int lists = 0;
        if (!string.IsNullOrWhiteSpace(playlists) && store.GetPlaylists().Count == 0)
        {
            var valid = new List<(string, string)>();
            foreach (var line in playlists.Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
                if (PlaylistInput.TryParse(line, out var id, out _)) valid.Add((id, line));
            store.SetPlaylists(valid);
            lists = valid.Count;
        }

        // 試作版の確認済みIDは Rule34Video の個別動画ページから記録したもの
        foreach (var id in reviewed)
            store.MarkReviewed(Sources.Rule34Video, id, Sources.CanonicalUrl(Sources.Rule34Video, id));

        store.SetSetting(SettingKeys.LegacyMigrated, DateTimeOffset.UtcNow.ToString("o"));
        return reviewed.Count + lists == 0 && string.IsNullOrWhiteSpace(archive)
            ? null
            : $"旧設定を移行しました（確認済み {reviewed.Count}件、再生リスト {lists}件）。";
    }
}
