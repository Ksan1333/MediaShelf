using System.IO;
using System.IO.Compression;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using MediaShelf.App.AiTagging;
using MediaShelf.App.Transcription;

namespace MediaShelf.Tests;

/// <summary>文字起こしのプログラムを入れる（本物の通信はせず、偽のサーバーから配る）。</summary>
public sealed class WhisperInstallTests : IDisposable
{
    private readonly TempDirectory _temp = new();

    public void Dispose() => _temp.Dispose();

    /// <summary>2026-12-21 ユーザー報告「Could not find a part of the path 'MediaShelf\tools\whisper\installed.txt'」: 初めて入れるときは tools\whisper がまだない。</summary>
    [Fact]
    public async Task InstallsIntoAnEmptyDataFolder_AndAgain()
    {
        var archive = Zip(("whisper-bin/whisper-cli.exe", "cli"), ("whisper-bin/whisper.dll", "dll"), ("whisper-bin/ggml-cuda.dll", "cuda"), ("whisper-bin/readme.txt", "要らない"));
        var model = "モデル"u8.ToArray();
        var server = new FakeServer(new() { ["whisper-bin-win-cuda-12.4.0-x64.zip"] = archive, ["ggml-test.bin"] = model });
        IReadOnlyList<AiModelFile> files = [File("whisper-bin-win-cuda-12.4.0-x64.zip", archive), File("ggml-test.bin", model)];
        var data = _temp.Combine("data");
        Assert.False(Directory.Exists(Path.Combine(data, "tools")));

        await WhisperTools.InstallAsync(new HttpClient(server), data, gpu: true, null, CancellationToken.None, files);
        var folder = Path.GetDirectoryName(WhisperTools.ProgramIn(data))!;
        Assert.Equal(["ggml-cuda.dll", "installed.txt", "whisper-cli.exe", "whisper.dll"], Directory.GetFiles(folder).Select(Path.GetFileName).Order(StringComparer.Ordinal));
        Assert.EndsWith(" gpu", System.IO.File.ReadAllText(Path.Combine(folder, "installed.txt")));
        Assert.True(System.IO.File.Exists(Path.Combine(WhisperTools.ModelsIn(data), "ggml-test.bin")));
        Assert.False(Directory.Exists(Path.Combine(data, "tools", "whisper-download")));

        // 入れ直し（印のファイルがある）も通る
        await WhisperTools.InstallAsync(new HttpClient(server), data, gpu: true, null, CancellationToken.None, files);
        Assert.True(System.IO.File.Exists(WhisperTools.ProgramIn(data)));
    }

    private static AiModelFile File(string name, byte[] bytes) => new(name, bytes.Length, Convert.ToHexStringLower(SHA256.HashData(bytes)));

    private static byte[] Zip(params (string Name, string Text)[] entries)
    {
        using var stream = new MemoryStream();
        using (var zip = new ZipArchive(stream, ZipArchiveMode.Create, leaveOpen: true))
            foreach (var (name, text) in entries)
            {
                using var writer = new StreamWriter(zip.CreateEntry(name).Open());
                writer.Write(text);
            }
        return stream.ToArray();
    }

    private sealed class FakeServer(Dictionary<string, byte[]> files) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(files.TryGetValue(request.RequestUri!.Segments[^1], out var bytes)
                ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(bytes) }
                : new HttpResponseMessage(HttpStatusCode.NotFound));
    }
}
