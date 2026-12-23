using System.IO;
using MediaShelf.Data;
using MediaShelf.Playback;
using Microsoft.Data.Sqlite;

namespace MediaShelf.App.Services;

/// <summary>曲の長さ（音声の画面の一覧）。一度読んだら index.db に覚える。</summary>
public sealed partial class LibraryService
{
    /// <summary>曲の長さを、分かったものから知らせる（読めない曲は 0）。画面のスレッドでは呼ばない。</summary>
    public void ReadLengths(IReadOnlyList<ContentEntry> tracks, Action<ContentEntry, double> found, CancellationToken cancel)
    {
        static string KeyOf(ContentEntry e) => CatalogStore.PathKey(e.FullPath) + (e.ZipEntry is { } inside ? "|" + inside : "");
        IReadOnlyDictionary<string, double> known;
        try
        {
            known = _index.Value.GetLengths([.. tracks.Select(t => (KeyOf(t), t.SizeBytes))]);
        }
        catch (Exception ex) when (ex is SqliteException or IOException)
        {
            known = new Dictionary<string, double>();
        }
        var rest = new List<ContentEntry>();
        foreach (var track in tracks)
        {
            if (known.TryGetValue(KeyOf(track), out var seconds))
                found(track, seconds);
            else
                rest.Add(track);
        }
        if (rest.Count == 0 || cancel.IsCancellationRequested)
            return;
        var read = new List<(string, long, double)>();
        try
        {
            using var reader = new LengthReader();
            foreach (var track in rest)
            {
                var seconds = reader.Read(track.MediaPath, cancel) ?? 0;
                if (cancel.IsCancellationRequested)
                    break;
                found(track, seconds);
                read.Add((KeyOf(track), track.SizeBytes, seconds));
            }
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
        {
            return; // 再生の部品が入っていない（長さは出さない）
        }
        finally
        {
            try
            {
                _index.Value.SaveLengths(read);
            }
            catch (Exception ex) when (ex is SqliteException or IOException)
            {
                // 覚えられなくても、次にまた読むだけ
            }
        }
    }
}
