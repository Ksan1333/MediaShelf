using System.IO.Pipes;
using System.Security.Principal;
using System.Text;
using MediaShelf.Platform;

namespace MediaShelf.Recovery.Helper;

internal static class HelperProgram
{
    private static async Task<int> Main(string[] args)
    {
        Console.OutputEncoding = Encoding.UTF8;
        try
        {
            switch (args)
            {
                case ["serve", var pipe]:
                    // 本体（一般の権限）が、つないできた管理者の Helper になりすませないように Anonymous を付ける
                    using (var stream = new NamedPipeClientStream(".", pipe, PipeDirection.InOut, PipeOptions.Asynchronous, TokenImpersonationLevel.Anonymous))
                    {
                        await stream.ConnectAsync(10_000);
                        await new HelperSession(stream).RunAsync();
                    }
                    return 0;

                case ["disks"]:
                    foreach (var d in PhysicalDisks.List())
                    {
                        var kind = d.IsSolidState switch { true => "SSD", false => "HDD", null => "種類は不明" };
                        Console.WriteLine($"disk:{d.Number}  {d.Model}  {Size(d.Size)}  {d.Bus}  {kind}  セクター {d.SectorSize}  {string.Join(' ', d.Mounts)}{(d.IsSystem ? "  （Windows が入っているので選べません）" : "")}");
                    }
                    return 0;

                case ["inspect", var spec]:
                    using (var source = new OpenSource(spec))
                    {
                        Console.WriteLine($"大きさ {Size(source.Length)}  表 {source.Table}");
                        foreach (var p in source.Partitions)
                            Console.WriteLine($"  {p.Number}: {p.FileSystem}  {Size(p.Length)}  先頭 {p.Offset:N0}  {p.Label} {p.Name}{(p.Problem is null ? "" : "  × " + p.Problem)}");
                    }
                    return 0;

                case ["list", var spec, var partition, .. var rest] when rest.Length <= 1:
                    using (var source = new OpenSource(spec))
                    {
                        var listing = source.List(int.Parse(partition), rest.FirstOrDefault() ?? "");
                        foreach (var e in listing.Entries)
                            Console.WriteLine($"{(e.IsLink ? "リンク" : e.IsDirectory ? "フォルダー" : Size(e.Size)),12}  {e.ModifiedUtc.ToLocalTime():yyyy-MM-dd HH:mm}  {e.Name}");
                        Console.WriteLine($"{listing.Entries.Count} 件{(listing.Damaged > 0 ? $"（読めなかった塊 {listing.Damaged}）" : "")}");
                    }
                    return 0;

                case ["hash", var spec, var partition, var path]:
                    using (var source = new OpenSource(spec))
                    {
                        var hash = source.Hash(int.Parse(partition), path, null, CancellationToken.None);
                        Console.WriteLine($"{hash.Sha256}  {hash.Size:N0} バイト");
                    }
                    return 0;

                case ["check-destination", var spec, var folder]:
                    var refused = SourceSpec.RefuseDestination(spec, folder);
                    Console.WriteLine(refused ?? "書き出せます（別の物理ディスクです）");
                    return refused is null ? 0 : 1;

                default:
                    Console.WriteLine("""
                        データの救出の読み取り（元のディスクには書きません）
                          disks                                        つながっているディスク
                          inspect <元>                                 パーティションとファイルシステム
                          list <元> <パーティション> [フォルダー]         フォルダーの中身
                          hash <元> <パーティション> <ファイル>           中身の SHA-256
                          check-destination <元> <フォルダー>            書き出し先にできるか
                        <元> は disk:2・volume:X・image:C:\…\x.img
                        """);
                    return 2;
            }
        }
        catch (TimeoutException)
        {
            Console.Error.WriteLine("MediaShelf とつながりませんでした");
            return 1;
        }
        catch (Exception ex) when (ex is IOException or DiskFormatException or UnauthorizedAccessException or FormatException)
        {
            Console.Error.WriteLine(ex.Message);
            return 1;
        }
    }

    private static string Size(long bytes) => bytes switch
    {
        >= 1L << 30 => $"{bytes / (double)(1L << 30):N1} GB",
        >= 1L << 20 => $"{bytes / (double)(1L << 20):N1} MB",
        >= 1L << 10 => $"{bytes / (double)(1L << 10):N1} KB",
        _ => $"{bytes} B",
    };
}
