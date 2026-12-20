using System.Diagnostics;
using System.IO;
using MediaShelf.Platform;
using MediaShelf.Recovery;
using MediaShelf.Recovery.Carving;
using MediaShelf.Recovery.Ntfs;
using MediaShelf.Recovery.Salvage;

namespace MediaShelf.App.Services;

/// <summary>データの救出の画面から、ディスクの一覧と Helper を使う口（テストでは差し替える）。</summary>
public interface IRecoveryGateway
{
    /// <summary>つながっている物理ディスク。眠っているディスクを待つので、裏で呼ぶ。</summary>
    IReadOnlyList<PhysicalDisk> ListDisks();

    /// <summary>フォルダーがある物理ディスクの番号（分からなければ空）。</summary>
    IReadOnlyList<int> DisksOf(string folder);

    /// <summary>空き（分からなければ null。足りなければ、写している途中で止まる）。</summary>
    long? FreeSpace(string folder);

    /// <summary>Helper を起動する。ディスクを読むときだけ管理者（Windows の確認が出る）。複製（.img）は、ふつうの権限で読める。</summary>
    Task<IRecoverySession> StartAsync(bool asAdministrator, CancellationToken ct);
}

/// <summary>つながっている Helper。閉じると、開いたディスクも閉じる。</summary>
public interface IRecoverySession : IAsyncDisposable
{
    bool IsOpen { get; }

    Task<OpenedSource> OpenAsync(string source, CancellationToken ct);

    Task CloseAsync(int source);

    ISalvageDisk DiskOf(int source);

    /// <summary>ディスクの生の中身（複製に使う）。読むたびに Helper の答えを待つので、裏で使う。</summary>
    IBlockSource RawOf(OpenedSource source);

    /// <summary>書き出し先にできない理由（Helper の側でも確かめる）。</summary>
    Task<string?> RefuseDestinationAsync(string source, string folder, CancellationToken ct);
}

public sealed class RecoveryGateway(string? helper = null) : IRecoveryGateway
{
    public IReadOnlyList<PhysicalDisk> ListDisks() => PhysicalDisks.List();

    public IReadOnlyList<int> DisksOf(string folder) => PhysicalDisks.NumbersOf(folder);

    public long? FreeSpace(string folder)
    {
        try
        {
            return new DriveInfo(Path.GetPathRoot(folder)!).AvailableFreeSpace;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return null; // ネットワークなど
        }
    }

    public async Task<IRecoverySession> StartAsync(bool asAdministrator, CancellationToken ct)
    {
        var exe = helper ?? RecoveryHelper.DefaultExe;
        if (asAdministrator || !File.Exists(exe))
            return new Session(await RecoveryHelper.StartAsync(exe, ct).ConfigureAwait(false)); // ないときの知らせは、こちらが出す
        return new Session(await RecoveryHelper.StartAsync(
            name => Process.Start(new ProcessStartInfo(exe) { CreateNoWindow = true, UseShellExecute = false, ArgumentList = { "serve", name }, WorkingDirectory = Path.GetDirectoryName(exe)! }),
            TimeSpan.FromSeconds(30), ct).ConfigureAwait(false));
    }

    internal sealed class Session(RecoveryHelper helper) : IRecoverySession
    {
        public bool IsOpen => helper.IsOpen;

        public Task<OpenedSource> OpenAsync(string source, CancellationToken ct) => helper.CallAsync<OpenedSource>("open", new OpenArgs(source), ct: ct);

        public async Task CloseAsync(int source)
        {
            try
            {
                await helper.CallAsync<object?>("close", new IdArgs(source)).ConfigureAwait(false);
            }
            catch (RecoveryHelperException)
            {
                // もう終わっている
            }
        }

        public ISalvageDisk DiskOf(int source) => new Disk(helper, source);

        public IBlockSource RawOf(OpenedSource source) => new Raw(helper, source);

        public async Task<string?> RefuseDestinationAsync(string source, string folder, CancellationToken ct) =>
            (await helper.CallAsync<DestinationResult>("check-destination", new DestinationArgs(source, folder), ct: ct).ConfigureAwait(false)).Refused;

        public ValueTask DisposeAsync() => helper.DisposeAsync();
    }

    /// <summary>Helper ごしに読むディスク。閉じるのは Helper の側（<see cref="Session.CloseAsync"/>）。</summary>
    private sealed class Raw(RecoveryHelper helper, OpenedSource source) : IBlockSource
    {
        public long Length => source.Length;

        public int SectorSize => source.SectorSize;

        public int ReadAt(long offset, Span<byte> buffer)
        {
            var done = 0;
            while (done < buffer.Length)
            {
                byte[]? data;
                try
                {
                    data = helper.CallAsync<RawResult>("read-raw", new RawArgs(source.Id, offset + done, Math.Min(ReadArgs.MaxCount, buffer.Length - done))).GetAwaiter().GetResult().Data;
                }
                catch (RecoveryHelperException ex)
                {
                    throw new IOException(ex.Message, ex);
                }
                if (data is null)
                    throw new BadSectorException(offset + done, "ディスクに読めない場所があります");
                if (data.Length == 0)
                    break;
                data.CopyTo(buffer[done..]);
                done += data.Length;
            }
            return done;
        }

        public void Dispose()
        {
        }
    }

    private sealed class Disk(RecoveryHelper helper, int source) : ISalvageDisk
    {
        public Task<NtfsListing> ListAsync(int partition, NtfsReference folder, CancellationToken ct) =>
            AskAsync<NtfsListing>("list", new PathArgs(source, partition, "", folder.Value), ct);

        public Task<ReadResult> ReadAsync(int partition, NtfsReference file, long offset, int count, CancellationToken ct) =>
            AskAsync<ReadResult>("read", new ReadArgs(source, partition, file.Value, offset, count), ct);

        public Task<MftChunk> ScanMftAsync(int partition, long from, CancellationToken ct) =>
            AskAsync<MftChunk>("scan-mft", new ScanArgs(source, partition, from), ct);

        public Task<CarveChunk> CarveAsync(int partition, bool all, long from, CancellationToken ct) =>
            AskAsync<CarveChunk>("carve", new CarveArgs(source, partition, all, from), ct);

        public Task<ReadResult> ReadFoundAsync(int partition, SalvageKind kind, ulong value, long length, long offset, int count, CancellationToken ct) =>
            AskAsync<ReadResult>("read", new ReadArgs(source, partition, value, offset, count, kind, length), ct);

        private async Task<T> AskAsync<T>(string command, object args, CancellationToken ct)
        {
            try
            {
                return await helper.CallAsync<T>(command, args, ct: ct).ConfigureAwait(false);
            }
            catch (RecoveryHelperException ex) when (helper.IsOpen)
            {
                throw new SalvageReadException(ex.Message);
            }
            catch (RecoveryHelperException ex)
            {
                throw new SalvageSourceLostException(ex.Message);
            }
        }
    }
}
