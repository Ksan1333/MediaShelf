using System.IO;
using System.Net.Http;
using System.Security.Cryptography;
using MediaShelf.App.Services;

namespace MediaShelf.App.AiTagging;

/// <summary>モデルのファイル（Hugging Face の固定した版。大きさと SHA-256 で確かめる）。</summary>
public sealed record AiModelFile(string Name, long Size, string Sha256);

/// <summary>
/// AI のタグのモデル（v0.51.0、ADR 0007。2026-10-30 ユーザー決定: 初回にアプリが取ってくる）。
/// 設定の「モデルを入れる」を押したときだけ、Hugging Face から版を固定して、データ領域の models\ に取ってくる。
/// 取るのはモデルだけで、画像は送らない。大きさか SHA-256 が合わなければ消して失敗にする。
/// </summary>
public static class AiTagModel
{
    public const string Repository = "SmilingWolf/wd-vit-tagger-v3";

    /// <summary>確かめた版（2026-10-30。ADR 0007）。</summary>
    public const string Revision = "7f6b584d0bd3f55c4531f14ba3d4761b2bccdc0f";

    public static IReadOnlyList<AiModelFile> Files { get; } =
    [
        new("model.onnx", 378_536_310, "35f23693620b668f4d53fd3c62bf65e40af739bc52c7eb0fbc49258b58d065b6"),
        new("selected_tags.csv", 308_468, "298633d94d0031d2081c0893f29c82eab7f0df00b08483ba8f29d1e979441217"),
    ];

    public static long TotalSize => Files.Sum(f => f.Size);

    public static string DirectoryIn(string dataDirectory) => Path.Combine(dataDirectory, "models", "wd-vit-tagger-v3");

    public static Uri UrlOf(AiModelFile file) => new($"https://huggingface.co/{Repository}/resolve/{Revision}/{file.Name}");

    /// <summary>すべてのファイルがそろっているか（大きさで見る。中身は取ったときに SHA-256 で確かめた）。</summary>
    public static bool IsInstalled(string directory, IReadOnlyList<AiModelFile>? files = null) =>
        (files ?? Files).All(f => new FileInfo(Path.Combine(directory, f.Name)) is { Exists: true } info && info.Length == f.Size);

    /// <summary>
    /// まだないファイルを取ってくる。progress には取り終えたバイト数（すべてのファイルの合計）を渡す。
    /// 途中のファイルは「.part」に書き、確かめてから名前を替える。止めた・失敗したときは「.part」を消す。
    /// </summary>
    public static async Task InstallAsync(HttpClient http, string directory, IProgress<long>? progress, CancellationToken cancellation,
        IReadOnlyList<AiModelFile>? files = null, Func<AiModelFile, Uri>? urlOf = null)
    {
        Directory.CreateDirectory(directory);
        long done = 0;
        foreach (var file in files ?? Files)
        {
            var path = Path.Combine(directory, file.Name);
            if (new FileInfo(path) is { Exists: true } info && info.Length == file.Size)
            {
                done += file.Size;
                progress?.Report(done);
                continue;
            }
            var part = path + ".part";
            try
            {
                using (var response = await http.GetAsync((urlOf ?? UrlOf)(file), HttpCompletionOption.ResponseHeadersRead, cancellation))
                {
                    response.EnsureSuccessStatusCode();
                    await using var source = await response.Content.ReadAsStreamAsync(cancellation);
                    await using var target = new FileStream(part, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 16, useAsync: true);
                    using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                    var buffer = new byte[1 << 16];
                    long written = 0;
                    int read;
                    while ((read = await source.ReadLiveAsync(buffer, cancellation)) > 0)
                    {
                        written += read;
                        if (written > file.Size)
                            throw new InvalidDataException($"{file.Name} の大きさが違います（{file.Size:N0} バイトのはず）");
                        hash.AppendData(buffer, 0, read);
                        await target.WriteAsync(buffer.AsMemory(0, read), cancellation);
                        progress?.Report(done + written);
                    }
                    if (written != file.Size)
                        throw new InvalidDataException($"{file.Name} の大きさが違います（{written:N0} / {file.Size:N0} バイト）");
                    var sha = Convert.ToHexStringLower(hash.GetHashAndReset());
                    if (sha != file.Sha256)
                        throw new InvalidDataException($"{file.Name} の中身が確かめた版と違います（SHA-256 が合いません）");
                }
                File.Move(part, path, overwrite: true);
                done += file.Size;
            }
            catch
            {
                File.Delete(part);
                throw;
            }
        }
    }
}
