namespace MediaShelf.Collecting;

/// <summary>m3u8 の中身から分かること。</summary>
public enum HlsType { Unknown, Master, Vod, Live }

/// <summary>
/// HLS の再生リスト（m3u8）を読んで、画質の一覧（master）か、録画済みの動画（VOD）か、生配信（live）かを見分ける。
/// 生配信は終わらないので保存しない（ページの広告の生配信を本編と間違えないため）。
/// </summary>
public static class HlsPlaylist
{
    public static HlsType Inspect(string? text)
    {
        if (string.IsNullOrEmpty(text) || !text.TrimStart('﻿', ' ', '\r', '\n').StartsWith("#EXTM3U", StringComparison.Ordinal)) return HlsType.Unknown;
        if (text.Contains("#EXT-X-STREAM-INF", StringComparison.Ordinal)) return HlsType.Master;
        // 終わりの印があるか、最初から全部そろっている（VOD）なら録画済み
        if (text.Contains("#EXT-X-ENDLIST", StringComparison.Ordinal) || text.Contains("#EXT-X-PLAYLIST-TYPE:VOD", StringComparison.Ordinal)) return HlsType.Vod;
        return text.Contains("#EXTINF", StringComparison.Ordinal) ? HlsType.Live : HlsType.Unknown;
    }

    /// <summary>master の最初の画質の再生リストの URL（相対なら master の URL を基準にする）。</summary>
    public static string? FirstVariant(string text, string masterUrl)
    {
        var lines = text.Split('\n').Select(l => l.Trim()).ToList();
        for (var i = 0; i < lines.Count; i++)
        {
            if (!lines[i].StartsWith("#EXT-X-STREAM-INF", StringComparison.Ordinal)) continue;
            var uri = lines.Skip(i + 1).FirstOrDefault(l => l.Length > 0 && !l.StartsWith('#'));
            if (uri is null) return null;
            return Uri.TryCreate(new Uri(masterUrl), uri, out var abs) ? abs.ToString() : null;
        }
        return null;
    }
}
