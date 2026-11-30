using System.Diagnostics;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace MediaShelf.App.Remote;

/// <summary>サーバーの今の状態（サーバーが書き、MediaShelf 本体の「スマホから見る」のページが読む）。Key は持ち主の鍵（読めなければ null）。</summary>
internal sealed record ServerStatus(int Pid, int? Port, string? Key, string? StartError, string? ShelfProblem, string Version);

/// <summary>
/// スマホから見るサーバー（<c>MediaShelf.exe --server</c>）と、MediaShelf 本体の「ツール › スマホから見る」のページをつなぐ（2026-11-30）。
/// サーバーは起動・起こし直し・止まるたびに <c>%LOCALAPPDATA%\MediaShelf-cache\remote\server.json</c> へ、ポート・持ち主の鍵・止まった理由を書く。
/// 鍵は Windows の DPAPI（今のユーザー）で暗号にして書くので、ほかのユーザーには読めない。鍵はサーバーを起動するたびに変わる。
/// </summary>
internal static class ServerLink
{
    private static readonly byte[] Entropy = "MediaShelf.Server.OwnerKey"u8.ToArray();

    public static string DirectoryPath =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "MediaShelf-cache", "remote");

    public static string FilePath => Path.Combine(DirectoryPath, "server.json");

    /// <summary>サーバーが書く（失敗しても動き続ける。ページはサーバーが止まっていると見る）。</summary>
    public static void Write(ServerStatus status, string? path = null)
    {
        path ??= FilePath;
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            using var ms = new MemoryStream();
            using (var w = new Utf8JsonWriter(ms))
            {
                w.WriteStartObject();
                w.WriteNumber("pid", status.Pid);
                if (status.Port is { } port) w.WriteNumber("port", port); else w.WriteNull("port");
                w.WriteString("key", status.Key is null ? null : Protect(status.Key));
                w.WriteString("startError", status.StartError);
                w.WriteString("shelfProblem", status.ShelfProblem);
                w.WriteString("version", status.Version);
                w.WriteEndObject();
            }
            var tmp = path + ".tmp";
            File.WriteAllBytes(tmp, ms.ToArray());
            File.Move(tmp, path, overwrite: true);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or CryptographicException)
        {
        }
    }

    /// <summary>
    /// ページが読む。ファイルがない・書いたプロセスがもう動いていない・読めないときは null（サーバーは止まっている）。
    /// <paramref name="isAlive"/> はテスト用（既定は、そのプロセス番号が今も動いているか）。
    /// </summary>
    public static ServerStatus? Read(string? path = null, Func<int, bool>? isAlive = null)
    {
        path ??= FilePath;
        try
        {
            if (!File.Exists(path))
                return null;
            using var doc = JsonDocument.Parse(File.ReadAllBytes(path));
            var root = doc.RootElement;
            var pid = root.GetProperty("pid").GetInt32();
            if (!(isAlive ?? IsAlive)(pid))
                return null;
            int? port = root.TryGetProperty("port", out var p) && p.ValueKind == JsonValueKind.Number ? p.GetInt32() : null;
            var key = root.TryGetProperty("key", out var k) && k.ValueKind == JsonValueKind.String ? Unprotect(k.GetString()!) : null;
            return new ServerStatus(pid, port, key, Str(root, "startError"), Str(root, "shelfProblem"), Str(root, "version") ?? "");
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException or KeyNotFoundException or InvalidOperationException
            or FormatException)
        {
            return null;
        }
    }

    /// <summary>サーバーが終わるとき：自分が書いたものなら消す。</summary>
    public static void Delete(int pid, string? path = null)
    {
        path ??= FilePath;
        try
        {
            if (Read(path, _ => true) is { } s && s.Pid == pid)
                File.Delete(path);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
        }
    }

    private static string? Str(JsonElement root, string name) =>
        root.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    private static bool IsAlive(int pid)
    {
        try
        {
            using var p = Process.GetProcessById(pid);
            return !p.HasExited;
        }
        catch (Exception e) when (e is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            return false;
        }
    }

    private static string Protect(string key) =>
        Convert.ToBase64String(ProtectedData.Protect(Encoding.UTF8.GetBytes(key), Entropy, DataProtectionScope.CurrentUser));

    private static string? Unprotect(string text)
    {
        try
        {
            return Encoding.UTF8.GetString(ProtectedData.Unprotect(Convert.FromBase64String(text), Entropy, DataProtectionScope.CurrentUser));
        }
        catch (Exception e) when (e is CryptographicException or FormatException)
        {
            return null;
        }
    }
}
