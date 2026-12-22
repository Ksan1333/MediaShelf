using System.Collections.Concurrent;
using System.Text.Json;
using MediaShelf.Core.Platform;

namespace MediaShelf.Creating;

/// <summary>モデルと一緒に置く付随情報（&lt;ファイル名&gt;.civitai.json。書くのは生成エンジン）。</summary>
public sealed record ModelSidecar
{
    public long ModelId { get; init; }
    public long VersionId { get; init; }
    public string ModelName { get; init; } = "";
    public string VersionName { get; init; } = "";
    public string BaseModel { get; init; } = "";
    public string[] TrainedWords { get; init; } = [];
    public string Sha256 { get; init; } = "";
    public string License { get; init; } = "";
    public string Url { get; init; } = "";
    public string? PreviewUrl { get; init; }
    public string[] Previews { get; init; } = [];
    public string[]? Tags { get; init; }
}

/// <summary>手持ちのモデル。</summary>
/// <param name="Kind">Checkpoint・LORA など（<see cref="ModelFiles.Folders"/>）。</param>
/// <param name="Name">ComfyUI で指定する名前（種類のフォルダーからの場所、区切りは /）。</param>
/// <param name="Archived">退避先（OFF）にある。ComfyUI からは見えない。</param>
public sealed record LocalModel(string Kind, string Name, string Path, long Size, ModelSidecar? Sidecar, bool Archived, string? Genre)
{
    public string Title => Sidecar is { ModelName.Length: > 0 } s ? s.ModelName : System.IO.Path.GetFileNameWithoutExtension(Name);
    public string BaseModel => Sidecar?.BaseModel ?? "";
    /// <summary>系統（分からなければ null）。LoRA が、選んだモデルで使えるかを見る。</summary>
    public ModelFamily? Family { get; init; }
}

/// <summary>
/// モデルのファイルの一覧・ON/OFF（ComfyUI の models と退避先の間で移す）・削除（ごみ箱へ）。
/// 生成エンジンの archive.rs・models.rs を移したもの。ComfyUI が使っているファイルは動かさない。
/// </summary>
public sealed class ModelFiles(KilnStore store, IRecycleBin trash)
{
    public static readonly (string Kind, string Folder, string Label)[] Folders =
    [
        ("Checkpoint", "checkpoints", "チェックポイント"), ("LORA", "loras", "LoRA"), ("TextualInversion", "embeddings", "埋め込み"), ("VAE", "vae", "VAE"),
        ("TextEncoder", "text_encoders", "テキストエンコーダー"), ("Controlnet", "controlnet", "ControlNet"), ("Upscaler", "upscale_models", "アップスケール"),
        ("DiffusionModel", "diffusion_models", "拡散モデル（動画など）"),
    ];

    static readonly string[] Extensions = [".safetensors", ".gguf", ".ckpt", ".pt", ".pth", ".bin"];
    const string InUse = "ComfyUI などが使っているため動かせません。ComfyUI を止めてから、もう一度試してください";

    readonly SemaphoreSlim moving = new(1, 1);

    public static bool IsModel(string path) => Extensions.Contains(Path.GetExtension(path).ToLowerInvariant());

    public static ModelSidecar? ReadSidecar(string model)
    {
        try { return JsonSerializer.Deserialize<ModelSidecar>(File.ReadAllText(model + ".civitai.json"), EngineProtocol.Json); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException) { return null; }
    }

    /// <summary>手持ちのモデル（ON と OFF）。種類・名前の順。ディスクを読むので、画面のスレッドでは呼ばない。</summary>
    public List<LocalModel> List() => [.. List(false), .. List(true)];

    /// <summary>ON（ComfyUI の models）か OFF（退避先）だけ。退避先は遅い外付けのことがあるので、画面は ON を先に出す。</summary>
    public List<LocalModel> List(bool archived)
    {
        var list = new List<LocalModel>();
        if ((archived ? store.ArchiveRoot : store.ModelsRoot) is not { } root) return list;
        foreach (var (kind, folder, _) in Folders)
        {
            var dir = new DirectoryInfo(Path.Combine(root, folder));
            if (!dir.Exists) continue;
            var files = dir.EnumerateFiles("*", new EnumerationOptions { RecurseSubdirectories = true }).ToList();
            var sides = files.Where(f => f.Name.EndsWith(SidecarEnd, StringComparison.OrdinalIgnoreCase)).ToDictionary(f => f.FullName, f => (f.Length, f.LastWriteTimeUtc), StringComparer.OrdinalIgnoreCase);
            foreach (var f in files.Where(f => IsModel(f.Name)).OrderBy(f => f.FullName, StringComparer.OrdinalIgnoreCase))
            {
                (long, DateTime, (long, DateTime)) stamp = (f.Length, f.LastWriteTimeUtc, sides.GetValueOrDefault(f.FullName + SidecarEnd));
                if (seen.TryGetValue(f.FullName, out var known) && known.Stamp == stamp && known.Model.Archived == archived)
                {
                    list.Add(known.Model);
                    continue;
                }
                var model = Read(kind, Path.GetRelativePath(dir.FullName, f.FullName).Replace('\\', '/'), f, archived);
                list.Add(model);
                // 一瞬読めなかっただけかもしれないもの（付随情報があるのに読めない・系統が分からない）は、覚えない
                if ((model.Sidecar is not null || !sides.ContainsKey(f.FullName + SidecarEnd)) && (model.Family is not null || kind is not ("Checkpoint" or "LORA")))
                    seen[f.FullName] = (stamp, model);
            }
        }
        return list;
    }

    const string SidecarEnd = ".civitai.json";

    /// <summary>前に読んだもの。中身（付随情報と見出し）を開くのは、大きさか日時が変わったときだけ。</summary>
    readonly ConcurrentDictionary<string, ((long, DateTime, (long, DateTime)) Stamp, LocalModel Model)> seen = new(StringComparer.OrdinalIgnoreCase);

    static LocalModel Read(string kind, string name, FileInfo f, bool archived)
    {
        var side = ReadSidecar(f.FullName);
        return new(kind, name, f.FullName, f.Length, side, archived, kind == "LORA" ? LoraInfo.Genre(name, side) : null) { Family = ModelFamilies.Of(kind, name, f.FullName, side) };
    }

    /// <summary>退避先にしてよい場所か（よければ null、だめなら理由）。</summary>
    public string? CheckArchive(string path)
    {
        if (store.ModelsRoot is not { } models) return "先に、設定で ComfyUI の場所を指定してください";
        if (!Path.IsPathFullyQualified(path)) return "退避先は、ドライブから始まる場所（E:\\models など）にしてください";
        return Inside(models, path) || Inside(path, models) ? "退避先は ComfyUI の models の外のフォルダーにしてください（入れ子にはできません）" : null;
    }

    static bool Inside(string root, string path)
    {
        var (r, p) = (Path.TrimEndingDirectorySeparator(Path.GetFullPath(root)), Path.TrimEndingDirectorySeparator(Path.GetFullPath(path)));
        return p.Equals(r, StringComparison.OrdinalIgnoreCase) || p.StartsWith(r + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>ON/OFF を切り替える（1 つずつ）。別のドライブへは、コピーして大きさを確かめてから元を消す。</summary>
    public async Task SetActiveAsync(LocalModel model, bool active, IProgress<double>? progress = null, CancellationToken ct = default)
    {
        if (model.Archived != active) return; // もうその場所にある
        if (store.ModelsRoot is not { } models) throw new IOException("先に、設定で ComfyUI の場所を指定してください");
        if (store.ArchiveRoot is not { } archive) throw new IOException("退避先がまだ決まっていません。モデルの画面の「退避先」で選んでください");
        if (CheckArchive(archive) is { } why) throw new IOException(why);
        var (from, to) = active ? (archive, models) : (models, archive);
        var dest = Path.Combine(to, RelativeModel(from, model.Path));
        await moving.WaitAsync(ct).ConfigureAwait(false);
        try { await Task.Run(() => Move(model.Path, dest, progress, ct), ct).ConfigureAwait(false); }
        finally { moving.Release(); }
        TouchFolders(models);
    }

    /// <summary>種類のフォルダー（checkpoints など）の中のモデルだけを扱う。</summary>
    static string RelativeModel(string root, string path)
    {
        var rel = Inside(root, path) ? Path.GetRelativePath(root, path) : "";
        var parts = rel.Split('\\', '/');
        if (parts.Length < 2 || !Folders.Any(f => f.Folder.Equals(parts[0], StringComparison.OrdinalIgnoreCase)) || !IsModel(rel))
            throw new IOException("モデルのフォルダー（checkpoints・loras など）の中のファイルだけを扱えます");
        return rel;
    }

    static string[] Companions(string model)
    {
        var stem = Path.Combine(Path.GetDirectoryName(model)!, Path.GetFileNameWithoutExtension(model));
        return [.. new[] { model + ".civitai.json", stem + ".preview.png", stem + ".preview.jpg", stem + ".preview.jpeg", stem + ".preview.webp" }.Where(File.Exists)];
    }

    static bool Busy(string path)
    {
        try { using var f = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.None); return false; }
        catch (IOException e) when ((e.HResult & 0xFFFF) is 32 or 33) { return true; }
    }

    static void Move(string src, string dest, IProgress<double>? progress, CancellationToken ct)
    {
        if (Busy(src)) throw new IOException(InUse);
        var extra = Companions(src);
        Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
        var size = new FileInfo(src).Length;
        if (File.Exists(dest))
        {
            // 前に動かしたときの残りに見えても、大きさだけでは同じものとは限らない。中身が同じときだけ元を消す
            if (new FileInfo(dest).Length != size || !SameContent(src, dest, ct)) throw new IOException($"移動先に、同じ名前で中身の違うファイルがあります: {dest}");
            File.Delete(src);
        }
        else if (Path.GetPathRoot(src)!.Equals(Path.GetPathRoot(dest), StringComparison.OrdinalIgnoreCase)) File.Move(src, dest);
        else CopyThenDelete(src, dest, size, progress, ct);
        progress?.Report(1);
        foreach (var c in extra)
        {
            // 付随情報が動かせなくてもモデルは使える
            try { File.Move(c, Path.Combine(Path.GetDirectoryName(dest)!, Path.GetFileName(c)), overwrite: true); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        }
    }

    static bool SameContent(string a, string b, CancellationToken ct)
    {
        using var x = File.OpenRead(a);
        using var y = File.OpenRead(b);
        var (p, q) = (new byte[4 << 20], new byte[4 << 20]);
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            var n = x.ReadAtLeast(p, p.Length, false);
            var m = y.ReadAtLeast(q, q.Length, false);
            if (!p.AsSpan(0, n).SequenceEqual(q.AsSpan(0, m))) return false;
            if (n == 0) return true;
        }
    }

    static void CopyThenDelete(string src, string dest, long size, IProgress<double>? progress, CancellationToken ct)
    {
        var free = new DriveInfo(Path.GetPathRoot(dest)!).AvailableFreeSpace;
        if (free < size + (512L << 20)) throw new IOException($"移動先のドライブの空きが足りません（要 {Gb(size)}・空き {Gb(free)}）");
        var part = dest + ".moving";
        try
        {
            using (var r = File.OpenRead(src))
            using (var w = new FileStream(part, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                var buf = new byte[8 << 20];
                long done = 0;
                for (int n; (n = r.Read(buf)) > 0;)
                {
                    ct.ThrowIfCancellationRequested();
                    w.Write(buf, 0, n);
                    done += n;
                    progress?.Report(size == 0 ? 1 : (double)done / size);
                }
                w.Flush(flushToDisk: true);
            }
            if (new FileInfo(part).Length != size) throw new IOException("コピーした大きさが元と合いません（元のまま残しました）");
            File.Move(part, dest);
        }
        catch { File.Delete(part); throw; }
        try { File.Delete(src); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            File.Delete(dest); // 両方に残さない（元のままにする）
            throw new IOException(InUse, e);
        }
    }

    static string Gb(long n) => $"{n / (double)(1L << 30):0.0} GB";

    /// <summary>ComfyUI の models と退避先の両方から、付随情報ごとごみ箱へ（失敗したら理由）。</summary>
    public string? Delete(LocalModel model)
    {
        var roots = new[] { store.ModelsRoot, store.ArchiveRoot }.OfType<string>().ToArray();
        if (roots.FirstOrDefault(r => Inside(r, model.Path)) is not { } root) return "ComfyUI の models か退避先の中のモデルだけを削除できます";
        string rel;
        try { rel = RelativeModel(root, model.Path); } catch (IOException e) { return e.Message; }
        var files = roots.Select(r => Path.Combine(r, rel)).Where(File.Exists).ToArray();
        if (files.Length == 0) return "ファイルが見つかりません（もう消えている可能性があります）";
        if (files.Any(Busy)) return InUse;
        string[] all = [.. files.SelectMany(f => Companions(f).Append(f))];
        foreach (var f in files) if (trash.CheckFits(f, new FileInfo(f).Length) is { } no) return no;
        if (trash.MoveToRecycleBin(all) is { } why) return why;
        if (store.ModelsRoot is { } m) TouchFolders(m);
        return null;
    }

    /// <summary>ComfyUI が一覧を読み直すように、フォルダーの日時を今にする（exFAT では、ファイルを足しても変わらないため）。</summary>
    public static void TouchFolders(string models)
    {
        foreach (var (_, folder, _) in Folders)
            try { if (Path.Combine(models, folder) is var d && Directory.Exists(d)) Directory.SetLastWriteTimeUtc(d, DateTime.UtcNow); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }
}
