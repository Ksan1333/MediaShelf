using System.IO;
using System.Text.RegularExpressions;
using MediaShelf.Core.Catalog;
using MediaShelf.Core.Model;
using MediaShelf.Data;
using MediaShelf.Organizing;
using SkiaSharp;

namespace MediaShelf.App.Services;

/// <summary>編集したものを保存した結果。できなければ Problem。Note は、できたが知らせておくこと。</summary>
/// <param name="Work">ライブラリに入ったときの作品。</param>
/// <param name="Size">できたファイルの大きさ（GIF・動画だけ）。</param>
public sealed record EditSaved(string? Path, WorkSummary? Work, string? Problem, string? Note = null, long Size = 0);

// 編集（docs/design/features/edit.md）。元のファイルは変えず、同じフォルダーに「名前_編集」で新しく作る。
public sealed partial class LibraryService
{
    /// <summary>編集したものを作るときの名前（同じ名前があれば「 (2)」から。編集したものをまた編集しても「_編集」は重ねない）。</summary>
    public static string EditedPath(string source, string extension) =>
        FreeName(Path.Combine(Path.GetDirectoryName(source)!, EditedName().Replace(Path.GetFileNameWithoutExtension(source), "") + "_編集" + extension));

    [GeneratedRegex(@"(?<=.)_編集( \(\d+\))?$")]
    private static partial Regex EditedName();

    /// <summary>このファイルを編集できない理由（できるなら null）。</summary>
    public string? EditProblem(string source)
    {
        if (LibraryPlace(LibraryRootsOnline(), source) is { } place && GetFolderPolicies().Resolve(place.RootId, place.RelativePath).Handling == FolderHandling.Keep)
            return "保管フォルダーには、新しいファイルを作りません";
        return IsUnderFolder(source, store.DataDirectory) ? "MediaShelf のデータのフォルダーの中のファイルは編集しません" : null;
    }

    /// <summary>編集した画像を、元の隣に新しいファイルとして保存し、ライブラリの作品ならタグなどを引き継ぐ。</summary>
    /// <param name="work">元の作品（ライブラリの外のファイルなら null）。</param>
    public EditSaved SavePictureEdit(string source, EditSource picture, PictureEdit edit, WorkSummary? work)
    {
        if (EditProblem(source) is { } refused)
            return new(null, null, refused);
        byte[] bytes;
        try
        {
            bytes = PictureEditor.Encode(picture, edit);
        }
        catch (Exception ex) when (ex is IOException or OutOfMemoryException)
        {
            return new(null, null, ex is OutOfMemoryException ? "メモリが足りませんでした" : ex.Message);
        }
        using (var made = SKBitmap.Decode(bytes))
            if (made is null || (made.Width, made.Height) != edit.Result(picture.Bitmap.Width, picture.Bitmap.Height))
                return new(null, null, "できた画像を読み直せませんでした");
        return KeepEdited(source, PictureEditor.ExtensionFor(source), partial => File.WriteAllBytes(partial, bytes), work);
    }

    /// <summary>GIF と動画の編集に使う ffmpeg（なければ null）。</summary>
    public Func<string?> EditFfmpeg { get; set; } = () => FfmpegOf(store.DataDirectory);

    /// <summary>編集した GIF を、元の隣に GIF か動画（MP4）として保存する。長くかかるので、裏の作業の列から呼ぶ。</summary>
    /// <param name="gif">元の GIF の中身（編集を始めたときに読んだもの）。</param>
    public EditSaved SaveMotionEdit(string source, byte[] gif, PictureEdit edit, bool video, WorkSummary? work, Action<double>? progress = null, CancellationToken cancel = default)
    {
        if (EditProblem(source) is { } refused)
            return new(null, null, refused);
        if (EditFfmpeg() is not { } ffmpeg)
            return new(null, null, "ffmpeg が見つかりません");
        string? folder = null;
        try
        {
            folder = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "MediaShelf", "edit", Guid.NewGuid().ToString("N"))).FullName;
            var (made, problem) = MotionEditor.Make(ffmpeg, gif, edit, video, folder, progress, cancel);
            if (made is null)
                return new(null, null, problem);
            if (work is not null)
                work = ListWorks([work.Id]).FirstOrDefault() ?? work; // 待っている間に、タグが変わっていることがある
            return KeepEdited(source, Path.GetExtension(made), partial => File.Copy(made, partial), work) with { Size = new FileInfo(made).Length };
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or OutOfMemoryException or System.ComponentModel.Win32Exception)
        {
            return new(null, null, ex is OutOfMemoryException ? "メモリが足りませんでした" : ex.Message);
        }
        finally
        {
            if (folder is not null)
                DeleteWorking(folder);
        }
    }

    /// <summary>編集した動画（またはその GIF・1 つの場面の画像）を、元の隣に保存する。長くかかるので、裏の作業の列から呼ぶ。</summary>
    public EditSaved SaveVideoEdit(string source, EditVideo video, PictureEdit edit, VideoMake make, WorkSummary? work, Action<double>? progress = null, CancellationToken cancel = default)
    {
        if (EditProblem(source) is { } refused)
            return new(null, null, refused);
        if (EditFfmpeg() is not { } ffmpeg)
            return new(null, null, "ffmpeg が見つかりません");
        string? folder = null, partial = null;
        try
        {
            var file = new FileInfo(source);
            if (!file.Exists)
                return new(null, null, "元のファイルが見つかりません");
            // 動画は大きいので、できたものを写さずに済むように、はじめから元と同じフォルダーに書く
            RemoveLeftParts(file.DirectoryName!);
            var needed = make.Form == VideoForm.Video ? (long)(file.Length * VideoEditor.LengthOf(video, edit) * edit.Motion.Speed / video.Seconds) : 0; // GIF は 30 秒までなので、余りに収まる
            if (MoveEnvironment.FreeSpace(source) is { } free && free < needed + EditMargin)
                return new(null, null, $"ドライブの空きが足りません（あと {MoveExecutor.FormatBytes(free)}）");
            partial = Path.Combine(file.DirectoryName!, EditingPrefix + Guid.NewGuid().ToString("N") + MoveExecutor.PartialSuffix);
            folder = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "MediaShelf", "edit", Guid.NewGuid().ToString("N"))).FullName;
            if (new VideoEditor(ffmpeg).Make(source, video, edit, make, partial, folder, progress, cancel) is { } problem)
                return new(null, null, problem);
            var size = new FileInfo(partial).Length;
            if (work is not null)
                work = ListWorks([work.Id]).FirstOrDefault() ?? work; // 待っている間に、タグが変わっていることがある
            return KeepEdited(source, make.Extension, to => File.Move(partial, to), work) with { Size = size };
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or OutOfMemoryException or System.ComponentModel.Win32Exception)
        {
            return new(null, null, ex is OutOfMemoryException ? "メモリが足りませんでした" : ex.Message);
        }
        finally
        {
            if (folder is not null)
                DeleteWorking(folder);
            if (partial is not null && File.Exists(partial))
                TryDelete(partial);
        }
    }

    /// <summary>書き出している途中のファイルの名前の始まり（終わりは <see cref="MoveExecutor.PartialSuffix"/>。一覧と見張りには出ない）。</summary>
    private const string EditingPrefix = "MediaShelf-編集-";

    /// <summary>書き出しのほかに空けておく量。</summary>
    private const long EditMargin = 256L << 20;

    /// <summary>前に、書き出している間に電源が切れたなどで残ったものを消す。</summary>
    private static void RemoveLeftParts(string folder)
    {
        foreach (var left in Directory.EnumerateFiles(folder, EditingPrefix + "*" + MoveExecutor.PartialSuffix).Where(f => DateTime.UtcNow - File.GetLastWriteTimeUtc(f) > TimeSpan.FromDays(2)).ToList())
            TryDelete(left);
    }

    private static void DeleteWorking(string folder)
    {
        try
        {
            Directory.Delete(folder, recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // 一時フォルダーなので、残っても Windows が片付ける
        }
    }

    /// <summary>できたものを、一時の名前で書いてから「名前_編集」にする。途中で失敗したら何も残さない。</summary>
    private EditSaved KeepEdited(string source, string extension, Action<string> write, WorkSummary? work)
    {
        var locks = LocksOf(source, work);
        var (path, problem) = ChangingFiles<(string?, string?)>(() =>
        {
            var partial = Path.Combine(Path.GetDirectoryName(source)!, Guid.NewGuid().ToString("N") + MoveExecutor.PartialSuffix);
            try
            {
                write(partial);
                if (File.Exists(source))
                    File.SetLastWriteTimeUtc(partial, File.GetLastWriteTimeUtc(source)); // 日付で並べたとき、元の隣に出す
                for (var i = 0; ; i++)
                {
                    var target = EditedPath(source, extension);
                    try
                    {
                        File.Move(partial, target); // 上書きしない
                        return (target, null);
                    }
                    catch (IOException) when (File.Exists(target) && i < 5)
                    {
                        // 名前を決めたあとに、同じ名前のファイルができた
                    }
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return (null, ex.Message);
            }
            finally
            {
                if (File.Exists(partial))
                    TryDelete(partial);
            }
        });
        if (path is null)
            return new(null, null, problem);
        var added = work is null ? null : CarryToEdited(work, AddEdited(path)); // ライブラリの外のファイルを直したものは、外のまま
        foreach (var id in locks)
            if (added is not null)
                store.AddToCollection(id, [added.Id]);
            else
                AddFilesToCollection(id, [path]);
        var note = work is not null && added is not null && LockedWorks(evenOpened: true) is var locked && locked(work) && !locked(added)
            ? "元は鍵のかかったコレクションの条件に合う作品ですが、できたファイルは合わないので、鍵の外に出ています" : null;
        return new(path, added, null, note);
    }

    /// <summary>元が入っている、鍵のかかったコレクション（できたものも同じ鍵の中に入れる）。</summary>
    private IReadOnlyList<string> LocksOf(string source, WorkSummary? work)
    {
        var locked = store.ListCollections().Where(c => c.IsLocked && c.Rule is null).Select(c => c.Id).ToHashSet(StringComparer.Ordinal);
        if (locked.Count == 0)
            return [];
        var pathOf = CollectionFilePaths();
        return [.. store.ListCollectionItems(null).Where(i => locked.Contains(i.CollectionId)
            && (i.WorkId is { } id ? id == work?.Id : string.Equals(pathOf(i), source, StringComparison.OrdinalIgnoreCase))).Select(i => i.CollectionId).Distinct()];
    }

    /// <summary>できたファイルをライブラリに入れる。1 つの作品にならなければ null。</summary>
    private WorkSummary? AddEdited(string path)
    {
        if (LibraryPlace(LibraryRootsOnline(), path) is not { } place || GetRoots().FirstOrDefault(r => r.Root.Id == place.RootId) is not { } root)
            return null;
        ChangingFiles(() => ScanFile(root, place.RelativePath));
        return ListWorks([.. store.FindWorkIds(place.RootId, [place.RelativePath])]) is [{ Unit: WorkUnit.File } made] ? made : null;
    }

    /// <summary>タグ・作者・年齢区分・確認済みの印を引き継ぐ（お気に入りは引き継がない）。</summary>
    private WorkSummary? CarryToEdited(WorkSummary from, WorkSummary? to)
    {
        if (to is null)
            return null;
        if (from.Tags.Count > 0)
            store.SetWorkTags(to.Id, to.Tags.Union(from.Tags, StringComparer.OrdinalIgnoreCase).ToList());
        string[] authors = [.. from.Facts.Where(f => f.Field == NameFields.Author).Select(f => f.Value)];
        if (authors.Except(to.Facts.Where(f => f.Field == NameFields.Author).Select(f => f.Value), StringComparer.Ordinal).Any())
            store.SetFactsManually(to.Id, NameFields.Author, authors);
        if (to.AgeRating != from.AgeRating || from.AgeRatingIsManual)
            store.SetAgeRatingManually(to.Id, from.AgeRating); // AI が決めた区分でも、できたものが未分類にならないように
        if (from.ReviewedAt is { } reviewed)
            store.SetReviewed([to.Id], reviewed);
        return ListWorks([to.Id]).FirstOrDefault() ?? to;
    }
}
