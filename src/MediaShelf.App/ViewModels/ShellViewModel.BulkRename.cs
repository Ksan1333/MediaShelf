using System.IO;
using CommunityToolkit.Mvvm.Input;
using MediaShelf.App.Services;
using MediaShelf.Core.Model;

namespace MediaShelf.App.ViewModels;

// ---- 名前をまとめて変更（2026-11-22 ユーザー希望「整理の 3: 複数選択での一括の名前の変更（連番・置換）」）----
// 複数選んで F2（右クリックの「名前をまとめて変更…」）で、置換か連番の決まりで名前を変える。入力のたびに「元 → 新」を一覧にし、
// 新しい名前どうしがぶつかるときは決定できない。ライブラリの作品は 1 件の名前の変更と同じく作品として変え（タグ・お気に入り・付属ファイルを保つ）、
// フォルダー画面のライブラリの外のファイルはファイルとして変える。保管フォルダーの作品・変えられない作品は飛ばす（理由を一覧に出す）。
public sealed partial class ShellViewModel
{
    /// <summary>まとめて名前を変える 1 件（Row は作品として変えるなら作品の行、Loose ならフォルダー画面のファイルの行）。</summary>
    private sealed record BulkRenameItem(string Title, WorkRow? Row, string? LoosePath, string Current, string Extension, string Folder)
    {
        public bool Loose => LoosePath is not null;
    }

    /// <summary>まとめて変える相手（一覧の並び）。フォルダー画面は選んだファイルとフォルダー、ほかの画面は選んだ作品。</summary>
    private List<GalleryItem> BulkRenameTargets()
    {
        if (IsFolderMode)
            return [.. Items.Where(i => i.IsSelected && i is FolderItem { Location.IsDisk: true } or WorkRow)];
        var targets = TargetsOf(null);
        return targets.Count > 0 || !IsMultiSelected ? [.. targets] : [.. SelectedWorks];
    }

    public string BulkRenameMenuText => BulkRenameTargets() is { Count: > 1 } targets ? $"名前をまとめて変更…（{targets.Count:N0} 件）" : "名前をまとめて変更…";

    public bool CanBulkRename => IsMultiSelected;

    [RelayCommand]
    private async Task BulkRenameAsync()
    {
        var targets = BulkRenameTargets();
        if (targets.Count < 2)
        {
            StatusText = "名前をまとめて変えるには、2 つ以上を選んでください";
            return;
        }
        var roots = _roots;
        var items = new List<BulkRenameItem>();
        var skipped = new List<string>();
        foreach (var target in targets)
        {
            if (target is FolderItem folderItem)
            {
                var path = Path.TrimEndingDirectorySeparator(folderItem.Location.Path);
                items.Add(new BulkRenameItem(folderItem.Title, null, path, Path.GetFileName(path), "", Path.GetDirectoryName(path) ?? ""));
                continue;
            }
            var source = (WorkRow)target;
            var row = IsLoose(source.Work) ? LibraryRowOf(source) ?? source : source;
            var loose = IsLoose(row.Work);
            if (!loose && row.Work.IsKept)
            {
                skipped.Add($"✕ {row.Title}: 保管フォルダーの作品なので変えません");
                continue;
            }
            var full = loose ? row.Work.SourcePath : _library.FullPathOf(row.Work, roots);
            if (full is null)
            {
                skipped.Add($"✕ {row.Title}: ドライブがつながっていません");
                continue;
            }
            var isFile = row.Work.Unit == WorkUnit.File;
            var name = Path.GetFileName(Path.TrimEndingDirectorySeparator(full));
            items.Add(new BulkRenameItem(row.Title, loose ? null : row, loose ? full : null, isFile ? Path.GetFileNameWithoutExtension(name) : name,
                isFile ? Path.GetExtension(name) : "", Path.GetDirectoryName(full) ?? ""));
        }
        // 作品といっしょに名前が変わる付属ファイル（「名前.ja.srt」など）は、別には変えない
        var works = items.Where(i => !i.Loose).ToList();
        items.RemoveAll(i => i.Loose && works.Exists(w => string.Equals(w.Folder, i.Folder, StringComparison.OrdinalIgnoreCase)
            && Path.GetFileName(i.LoosePath!).StartsWith(w.Current + ".", StringComparison.OrdinalIgnoreCase)));
        if (items.Count == 0)
        {
            StatusText = skipped.Count > 0 ? skipped[0].TrimStart('✕', ' ') : "名前を変えられる作品がありません";
            return;
        }

        var rule = _dialogs.PromptBulkRename($"{items.Count:N0} 件の名前をまとめて変更", items[0].Current, r => PreviewBulkRename(items, r, skipped));
        if (rule is null)
            return;
        var changes = items.Select((item, i) => (Item: item, Name: rule.Apply(item.Current, i).Trim()))
            .Where(c => c.Name != c.Item.Current).ToList();
        if (changes.Count == 0)
            return;
        var activity = BeginActivity($"{changes.Count:N0} 件の名前を変えています…");
        List<(BulkRenameItem Item, string? Error)> results;
        try
        {
            results = await Task.Run(() => changes.Select(c => (c.Item, Error: RenameOne(c.Item, c.Name, roots))).ToList());
        }
        finally
        {
            EndActivity(activity);
        }
        var ids = results.Where(r => !r.Item.Loose).Select(r => r.Item.Row!.Work.Id).ToList();
        if (ids.Count > 0)
            await MergeWorksAsync(ids);
        await NoteLooseChangesAsync(results.Where(r => r.Item.Loose && r.Error is null).Select(r => r.Item.LoosePath!), mayBeNew: true);
        if (IsFolderMode)
            await RereadFolderAsync();
        var failed = results.Where(r => r.Error is not null).ToList();
        var done = results.Count - failed.Count;
        StatusText = failed.Count == 0
            ? $"{done:N0} 件の名前を変えました"
            : $"{done:N0} 件の名前を変えました（{failed.Count:N0} 件は変えられませんでした。「{failed[0].Item.Title}」: {failed[0].Error}）";
    }

    /// <summary>1 件の名前を変える（裏のスレッドで動く）。失敗したら理由を返す。</summary>
    private string? RenameOne(BulkRenameItem item, string name, IReadOnlyList<RootStatus> roots)
    {
        if (item.Loose)
        {
            var full = item.LoosePath!;
            var (error, target) = LibraryService.PlanLooseRename(full, name);
            return target is null ? (string.IsNullOrEmpty(error) ? null : error) : _library.RenameOutside(full, target);
        }
        var plan = _library.PlanRename(item.Row!.Work, roots, name);
        return plan.IsValid ? _library.Rename(item.Row.Work, plan) : plan.Error;
    }

    /// <summary>変更内容（「元 → 新」の行）。新しい名前が空・使えない・ぶつかるときは Error。</summary>
    private static RenamePreview PreviewBulkRename(IReadOnlyList<BulkRenameItem> items, BulkRenameRule rule, IReadOnlyList<string> skipped)
    {
        var lines = new List<string>();
        var names = items.Select((item, i) => rule.Apply(item.Current, i).Trim()).ToList();
        string? error = null;
        var changed = 0;
        var seen = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < items.Count; i++)
        {
            var (item, name) = (items[i], names[i]);
            var next = name + item.Extension;
            if (name.Length == 0)
                error ??= $"「{item.Current}」の新しい名前が空になります";
            else if (name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
                error ??= "名前に使えない文字があります（\\ / : * ? \" < > |）";
            else if (name.EndsWith('.'))
                error ??= "名前の最後に「.」は使えません";
            var key = Path.Combine(item.Folder, next);
            if (seen.TryGetValue(key, out var other))
                error ??= $"「{other}」と「{item.Current + item.Extension}」が同じ名前（{next}）になります";
            else
                seen[key] = item.Current + item.Extension;
            if (name == item.Current)
                continue;
            changed++;
            if (lines.Count < 300)
                lines.Add($"{item.Current}{item.Extension}  →  {next}");
        }
        // 選んだもののうち、名前を変えない作品の名前と同じになるものもぶつかる（変える作品どうしは上で確かめた）
        if (changed == 0)
            error ??= rule.Numbering || rule.Find.Length > 0 ? "名前の変わる作品がありません" : "";
        if (changed > lines.Count)
            lines.Add($"…ほか {changed - lines.Count:N0} 件");
        lines.AddRange(skipped);
        return new RenamePreview(error, lines);
    }
}
