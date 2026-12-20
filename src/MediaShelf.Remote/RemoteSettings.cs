using System.Text.Json;
using System.Text.Json.Serialization;

namespace MediaShelf.Remote;

/// <summary>設定（remote\settings.json）。MediaRelay の settings.json と同じ形（移行のときにそのまま写せる）。</summary>
public sealed record RemoteSettings
{
    /// <summary>段階 3 までは 8766（MediaRelay の 8765 と並べて使う）。段階 4 で 8765 に移る（設計書 3.3・10 章）。</summary>
    public const int DefaultPort = 8766;

    public int Port { get; init; } = DefaultPort;
    /// <summary>スマホに見せる PC の名前。</summary>
    public string ServerName { get; init; } = DefaultServerName();
    /// <summary>ffmpeg の場所。空なら PATH から探す。</summary>
    public string? FfmpegPath { get; init; }
    /// <summary>一時停止中か（スマホ・ブラウザーからの接続を断る）。</summary>
    public bool Paused { get; init; }
    /// <summary>棚（漫画）に R18 の作品を出さない（外の端末に見せるもの。設計書 9.3）。既定は出す。</summary>
    public bool ShelfHideR18 { get; init; }
    /// <summary>初めて起動したときに「Windows の起動時に起動」を入れたか（既定で入れる。入れたあとは持ち主の選んだまま）。</summary>
    public bool AutostartInitialized { get; init; }

    public static string DefaultServerName()
    {
        foreach (var k in new[] { "COMPUTERNAME", "HOSTNAME" })
        {
            var v = Environment.GetEnvironmentVariable(k);
            if (!string.IsNullOrWhiteSpace(v)) return v.Trim();
        }
        return "MediaShelf-PC";
    }

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { WriteIndented = true, DefaultIgnoreCondition = JsonIgnoreCondition.Never };

    public static RemoteSettings Load(string dataDir)
    {
        var path = Path.Combine(dataDir, "settings.json");
        return Read(path) ?? Read(path + PreviousSuffix) ?? new RemoteSettings();
    }

    /// <summary>1 つ前の設定（壊れて読めないときに使う）。</summary>
    private const string PreviousSuffix = ".previous";

    /// <summary>読む（ない・壊れているなら null）。ほかのプログラムが一時つかんでいるだけなら、少し待って読み直す。</summary>
    private static RemoteSettings? Read(string path)
    {
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                return File.Exists(path) ? JsonSerializer.Deserialize<RemoteSettings>(File.ReadAllBytes(path), Json) : null;
            }
            catch (JsonException)
            {
                return null;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                if (attempt >= 5) return null;
                Thread.Sleep(100);
            }
        }
    }

    /// <summary>書きかけで壊れないよう、一時ファイルに書いてから置き換える。</summary>
    public void Save(string dataDir)
    {
        Directory.CreateDirectory(dataDir);
        var tmp = Path.Combine(dataDir, "settings.json.tmp");
        File.WriteAllBytes(tmp, JsonSerializer.SerializeToUtf8Bytes(this, Json));
        var path = Path.Combine(dataDir, "settings.json");
        if (Read(path) is not null) // 壊れたものを控えにしない
        {
            try { File.Copy(path, path + PreviousSuffix, overwrite: true); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { /* 控えがなくても、保存はする */ }
        }
        File.Move(tmp, path, overwrite: true);
    }
}
