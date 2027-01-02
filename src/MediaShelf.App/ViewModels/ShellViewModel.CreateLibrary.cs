using System.IO;
using MediaShelf.App.Services;
using MediaShelf.Core.Model;

namespace MediaShelf.App.ViewModels;

/// <summary>「ライブラリに入れる」で入れる 1 件（今の場所と、生成結果で付けた★）。</summary>
public sealed record CreatedFile(string Path, int Rating);

/// <summary>
/// 生成結果の「ライブラリに入れる」（2026-12-16）。メディア「生成作品」の対象フォルダーの <c>年-月</c> へファイルを移し、ライブラリに読み込んで★を付ける。
/// メディア「生成作品」がなければ、置き場を選んでもらって作る。生成の記録（kiln.db）の場所は、移すたびに呼ぶ側が書き換える。
/// </summary>
public sealed partial class ShellViewModel
{
    public const string CreatedMediaName = "生成作品";

    /// <summary>作るの画面の確認（削除など）。</summary>
    public bool ConfirmCreate(string heading, string message, IReadOnlyList<string> details, string confirmText) => _dialogs.Confirm(heading, message, details, confirmText);

    public string? PickCreateFolder(string title) => _dialogs.PickFolder(title);

    public string? PromptCreate(string heading, string message, string initial, string confirmText, Func<string, string?> validate) =>
        _dialogs.PromptText(heading, message, initial, confirmText, [], validate);

    /// <summary>メディア「生成作品」の置き場（なければ null）。</summary>
    public string? CreatedLibraryFolder
    {
        get
        {
            if (_media.FirstOrDefault(m => m.Name == CreatedMediaName) is not { Folders: [var folder, ..] })
                return null;
            var root = _roots.FirstOrDefault(r => r.Root.Id == folder.RootId)?.CurrentPath;
            return root is null ? null : Path.GetFullPath(Path.Combine(root, folder.RelativePath));
        }
    }

    /// <summary>メディア「生成作品」に入っているファイルか。</summary>
    public bool IsInCreatedLibrary(string path) =>
        CreatedLibraryFolder is { } folder && path.StartsWith(Path.TrimEndingDirectorySeparator(folder) + "\\", StringComparison.OrdinalIgnoreCase);

    /// <param name="moved">移したあとに呼ぶ（前の場所, 新しい場所）。失敗（例外）なら、ファイルを元へ戻す。</param>
    /// <returns>入れた数と、入れられなかった理由。</returns>
    public async Task<(int Added, List<string> Failed)> AddCreatedToLibraryAsync(IReadOnlyList<CreatedFile> files, Action<string, string> moved)
    {
        if (files.Count == 0 || await EnsureCreatedFolderAsync() is not { } folder)
            return (0, []);
        var (done, failed) = await Task.Run(() => MoveCreated(files, folder, moved));
        if (done.Count > 0)
            await ReadCreatedAsync(done);
        return (done.Count, failed);
    }

    private async Task<string?> EnsureCreatedFolderAsync()
    {
        if (CreatedLibraryFolder is { } folder)
        {
            if (await _drives.QueryAsync(() => Directory.Exists(Path.GetPathRoot(folder))))
                return folder;
            StatusText = "メディア「生成作品」の置き場のドライブがつながっていません";
            return null;
        }
        if (_media.Any(m => m.Name == CreatedMediaName))
        {
            StatusText = "メディア「生成作品」の対象フォルダーが使えません。メディア別の画面の右クリック →「このメディアの設定…」で確かめてください";
            return null;
        }
        if (_dialogs.PickFolder("生成した画像の置き場を選ぶ（この中に「生成作品」フォルダーを作ります）") is not { } parent)
            return null;
        var made = Path.GetFileName(Path.TrimEndingDirectorySeparator(parent)) == CreatedMediaName ? parent : Path.Combine(parent, CreatedMediaName);
        try { await _drives.QueryAsync(() => Directory.CreateDirectory(made)); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            StatusText = "置き場のフォルダーを作れませんでした: " + e.Message;
            return null;
        }
        if (ToPickedMediaFolder(made) is not { } target)
            return null;
        string[] extensions = [.. MediaShelf.Core.Catalog.MediaExtensions.DefaultsOf(MediaKind.Image), "mp4", "webm"];
        var request = new MediaEditRequest(CreatedMediaName, "palette", MediaKind.Image, [.. extensions.Distinct()], [target], null, ReadAiPrompt: true);
        if (!await SaveMediaAsync(null, request))
            return null;
        if (_media.FirstOrDefault(m => m.Name == CreatedMediaName) is { } added)
            SetMediaListView(added.Id, GroupBy.Tree, GroupDisplay.Folders);
        return CreatedLibraryFolder;
    }

    private (List<CreatedFile> Done, List<string> Failed) MoveCreated(IReadOnlyList<CreatedFile> files, string folder, Action<string, string> moved)
    {
        var (done, failed) = (new List<CreatedFile>(), new List<string>());
        using var own = _library.OwnChanges.Begin();
        foreach (var file in files)
        {
            var name = Path.GetFileName(file.Path);
            try
            {
                if (!File.Exists(file.Path))
                {
                    failed.Add($"{name}: ファイルがありません");
                    continue;
                }
                var month = Path.Combine(folder, File.GetLastWriteTime(file.Path).ToString("yyyy-MM", System.Globalization.CultureInfo.InvariantCulture));
                Directory.CreateDirectory(month);
                var target = FreeName(month, name);
                File.Move(file.Path, target);
                try { moved(file.Path, target); }
                catch
                {
                    File.Move(target, file.Path);
                    throw;
                }
                done.Add(file with { Path = target });
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or Microsoft.Data.Sqlite.SqliteException)
            {
                failed.Add($"{name}: {e.Message}");
            }
        }
        return (done, failed);
    }

    private static string FreeName(string folder, string name)
    {
        var target = Path.Combine(folder, name);
        for (var i = 2; File.Exists(target); i++)
            target = Path.Combine(folder, $"{Path.GetFileNameWithoutExtension(name)} ({i}){Path.GetExtension(name)}");
        return target;
    }

    /// <summary>入れたものだけをライブラリに読み込んで、★を付ける。</summary>
    private async Task ReadCreatedAsync(List<CreatedFile> files)
    {
        while (IsScanning) // 同じルートを 2 つ同時に書かない
            await Task.Delay(500);
        var roots = await Task.Run(_library.GetRoots);
        var scopes = SavedFolderScopes(roots, files.Select(f => f.Path));
        await Task.Run(() =>
        {
            foreach (var (root, folders) in scopes)
                _library.ScanFolders(root, folders);
        });
        await MergeScannedAsync(scopes);
        var byPath = files.Where(f => f.Rating > 0).ToDictionary(f => f.Path, f => Math.Min(5, f.Rating), StringComparer.OrdinalIgnoreCase);
        if (byPath.Count == 0)
            return;
        var bases = roots.Where(r => r.CurrentPath is not null).ToDictionary(r => r.Root.Id, r => r.CurrentPath!);
        var rated = _allWorks.Where(w => bases.ContainsKey(w.RootId))
            .Select(w => (Work: w, Rating: byPath.GetValueOrDefault(Path.Combine(bases[w.RootId], w.SourcePath))))
            .Where(w => w.Rating > 0).GroupBy(w => w.Rating, w => w.Work).ToList();
        if (rated.Count == 0)
            return;
        await Task.Run(() =>
        {
            foreach (var group in rated)
                _library.SetRating([.. group], group.Key);
        });
        await ReloadAsync();
    }
}
