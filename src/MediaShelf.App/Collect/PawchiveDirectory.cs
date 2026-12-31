using System.IO;
using System.Net.Http;
using System.Text.Json;
using MediaShelf.App.Collect.Downloads;
using MediaShelf.Collecting;

namespace MediaShelf.App.Collect;

/// <summary>
/// Pawchive の作者の一覧（約 10 万人）。作者のページを探すのと、投稿の一覧に作者の名前を出すのに使う。
/// 大きいので、データフォルダの cache に控えを置いて使い回す。画面のスレッドで使う。
/// </summary>
public sealed class PawchiveDirectory(string dataFolder, Action<string> log)
{
    /// <summary>控えを新しいとみなす長さと、取れなかったあとに次に取りに行くまで。</summary>
    static readonly TimeSpan FreshFor = TimeSpan.FromDays(1), RetryAfter = TimeSpan.FromMinutes(10);

    readonly string path = Path.Combine(dataFolder, "cache", "pawchive-creators.json");
    readonly SemaphoreSlim gate = new(1, 1);
    PawchiveCreators? list;
    DateTime takenAt, failedAt = DateTime.MinValue;

    /// <summary>作者の一覧。取れないときは、古い控えか null。</summary>
    /// <param name="fresh">1 日より古い控えなら取り直す。false なら、控えがあれば、古くてもそれを使う。</param>
    public async Task<PawchiveCreators?> GetAsync(bool fresh)
    {
        if (IsEnough(fresh)) return list;
        await gate.WaitAsync();
        try
        {
            if (list is null && File.Exists(path))
                await ReadAsync(await File.ReadAllTextAsync(path), File.GetLastWriteTimeUtc(path));
            if (IsEnough(fresh) || DateTime.UtcNow - failedAt < RetryAfter) return list;
            var json = await DownloadService.GetPawchiveCreatorsJsonAsync(CancellationToken.None);
            await ReadAsync(json, DateTime.UtcNow);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            await File.WriteAllTextAsync(path + ".tmp", json);
            File.Move(path + ".tmp", path, overwrite: true);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or IOException or UnauthorizedAccessException or JsonException or FormatException)
        {
            failedAt = DateTime.UtcNow;
            log($"Pawchive の作者の一覧を取れない：{ex.GetType().Name} {ex.Message}");
        }
        finally
        {
            gate.Release();
        }
        return list;
    }

    bool IsEnough(bool fresh) => list is not null && !(fresh && DateTime.UtcNow - takenAt > FreshFor);

    async Task ReadAsync(string json, DateTime at)
    {
        list = await Task.Run(() => PawchiveCreators.Parse(json));
        takenAt = at;
        log($"Pawchive の作者の一覧 {list.Count}人");
    }
}
