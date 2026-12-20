using MediaShelf.Core.Platform;

namespace MediaShelf.Creating;

public sealed record Cleanup(int Items, int Files, long Bytes, List<string> Failed);

/// <summary>生成した画像・動画・参考画像のファイルの片付け（ごみ箱へ。記録は残す）。</summary>
public sealed class KilnFiles(KilnStore store, IRecycleBin trash)
{
    /// <summary>
    /// 除外した画像のうち、★がなく、days 日より前のものを片付ける。apply が false なら数えるだけ。
    /// 画像のフォルダーの外にあるもの（ライブラリに入れたものなど）には触れない。
    /// </summary>
    public Cleanup CleanRejected(int days, bool apply) => Clean(
        store.OldRejected(DateTimeOffset.UtcNow.AddDays(-days)).Select(i => (i.Id, (string?[])[i.Path, i.Upscaled])), store.ImagesDir, apply, store.MarkImagesDeleted);

    /// <summary>★も採用もない不良の動画を片付ける。</summary>
    public Cleanup CleanSlumped(bool apply) => Clean(store.SlumpedClips().Select(c => (c.Id, Files(c))), store.VideosDir, apply, store.MarkClipsDeleted);

    /// <summary>選んだ画像をごみ箱へ（記録は残す）。</summary>
    public Cleanup DeleteImages(IEnumerable<long> ids) => Clean(
        store.Images(ids).Select(i => (i.Id, (string?[])[i.Path, i.Upscaled])), store.ImagesDir, true, store.MarkImagesDeleted);

    public Cleanup DeleteClips(IEnumerable<KilnClip> clips) => Clean(clips.Select(c => (c.Id, Files(c))), store.VideosDir, true, store.MarkClipsDeleted);

    // つないだ動画のサムネイルと最後のコマは、前の動画のもの（そちらで消す）
    static string?[] Files(KilnClip c) => c.SourceKind == "join" ? [c.Path] : [c.Path, c.Thumb, c.LastFrame];

    Cleanup Clean(IEnumerable<(long Id, string?[] Paths)> rows, string root, bool apply, Func<IEnumerable<long>, int> mark)
    {
        var result = new Cleanup(0, 0, 0, []);
        var done = new List<long>();
        foreach (var (id, paths) in rows)
        {
            // ドライブがつながっていないだけのものを「消した」と記録しない
            if (paths.OfType<string>().FirstOrDefault(p => !Directory.Exists(Path.GetPathRoot(p))) is { } away) { result.Failed.Add($"置き場所のドライブが見つからないため残しました: {away}"); continue; }
            var files = paths.OfType<string>().Where(File.Exists).ToArray();
            if (files.Any(f => !Inside(root, f))) { result.Failed.Add($"生成のフォルダーの外にあるため残しました: {files[0]}"); continue; }
            var bytes = files.Sum(f => new FileInfo(f).Length);
            if (apply && files.Length > 0 && (trash.CheckFits(files[0], bytes) ?? trash.MoveToRecycleBin(files)) is { } why) { result.Failed.Add($"{files[0]}: {why}"); continue; }
            done.Add(id);
            result = result with { Items = result.Items + 1, Files = result.Files + files.Length, Bytes = result.Bytes + bytes };
        }
        if (apply && done.Count > 0) mark(done);
        return result;
    }

    /// <summary>参考画像を消す（画像はごみ箱へ、記録は消す）。失敗したら理由。</summary>
    public string? DeleteRefs(IReadOnlyList<long> ids)
    {
        if (store.MissingWorkDir is { } away) return $"作業フォルダーが見つからないため、消していません（{away}）。ドライブをつないでからもう一度試してください";
        var root = Path.Combine(store.ImagesDir, "refs");
        var rows = store.Refs(ids);
        var files = rows.SelectMany(r => new[] { r.File, r.Thumb }).OfType<string>().Where(f => Inside(root, f) && File.Exists(f)).ToArray();
        if (files.Length > 0 && trash.MoveToRecycleBin(files) is { } why) return why;
        store.DeleteRefs(rows.Select(r => r.Id));
        return null;
    }

    static bool Inside(string root, string path) =>
        Path.GetFullPath(path).StartsWith(Path.TrimEndingDirectorySeparator(Path.GetFullPath(root)) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);

    public static (int Files, long Bytes) SizeOf(string dir)
    {
        if (!Directory.Exists(dir)) return default;
        var all = new DirectoryInfo(dir).EnumerateFiles("*", new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = FileAttributes.ReparsePoint }).Select(f => f.Length).ToArray();
        return (all.Length, all.Sum());
    }
}
