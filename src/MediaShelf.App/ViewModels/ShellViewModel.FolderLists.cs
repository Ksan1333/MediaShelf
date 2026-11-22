using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using MediaShelf.App.Services;
using MediaShelf.Core.Catalog;
using MediaShelf.Core.Model;

namespace MediaShelf.App.ViewModels;

/// <summary>設定の「受信箱のフォルダー」「R18 のフォルダー」の 1 行（v0.61.0）。Text は「ルートの名前\相対パス」。</summary>
public sealed record FolderListRow(MediaFolder Folder, string Text);

/// <summary>
/// v0.61.0: 設定で、扱いを「受信箱」にするフォルダーと、既定の年齢区分を R18 にするフォルダーを選ぶ。
/// フォルダー画面の右クリック（扱い・既定の年齢区分）と同じ設定を書く（中のフォルダー・作品が受け継ぐ）。ファイルには触れない。
/// </summary>
public partial class ShellViewModel
{
    [ObservableProperty]
    private IReadOnlyList<FolderListRow> _inboxFolderRows = [];

    [ObservableProperty]
    private IReadOnlyList<FolderListRow> _r18FolderRows = [];

    /// <summary>自動で新着の整理になる、登録したフォルダーのすぐ下の @tmp（あるものだけ。2026-11-12 設定に並べる）。</summary>
    [ObservableProperty]
    private IReadOnlyList<FolderListRow> _autoInboxFolderRows = [];

    public bool HasNoInboxFolderRows => InboxFolderRows.Count == 0 && AutoInboxFolderRows.Count == 0;

    partial void OnAutoInboxFolderRowsChanged(IReadOnlyList<FolderListRow> value) => OnPropertyChanged(nameof(HasNoInboxFolderRows));

    public bool HasNoR18FolderRows => R18FolderRows.Count == 0;

    partial void OnInboxFolderRowsChanged(IReadOnlyList<FolderListRow> value) => OnPropertyChanged(nameof(HasNoInboxFolderRows));

    partial void OnR18FolderRowsChanged(IReadOnlyList<FolderListRow> value) => OnPropertyChanged(nameof(HasNoR18FolderRows));

    /// <summary>あると確かめた @tmp のフォルダー（裏で確かめた結果。2026-11-20 フリーズ対策 #3）。</summary>
    private IReadOnlySet<MediaFolder> _tempFolders = new HashSet<MediaFolder>();

    private int _tempFoldersVersion;

    private Task _tempFoldersTask = Task.CompletedTask;

    /// <summary>@tmp のフォルダーの有無を確かめ終わるまで（テスト・画面の書き出し用）。</summary>
    public Task FolderChecks => _tempFoldersTask;

    /// <summary>フォルダーの一覧の並び（「ルート名\フォルダー」を \ ごとにエクスプローラーと同じ名前の順で比べる。親が先。2026-11-20）。</summary>
    private static readonly IComparer<string> FolderTextOrder = Comparer<string>.Create(ExplorerOrder.ComparePaths);

    /// <summary>読み込んだフォルダー設定から 2 つの一覧を作る（外したルートのものは出さない）。</summary>
    private void RefreshFolderListRows()
    {
        UiActivity.Mark("RefreshFolderListRows"); // 2026-11-20 フリーズ対策の見張り（@tmp の有無は裏で確かめる。#3）
        var known = _roots.Select(r => r.Root.Id).ToHashSet();
        List<FolderListRow> Rows(Func<FolderSetting, bool> match) => _policies.All
            .Where(s => known.Contains(s.RootId) && match(s))
            .Select(s => new MediaFolder(s.RootId, s.RelativePath))
            .Select(f => new FolderListRow(f, DescribeMediaFolder(f)))
            .OrderBy(r => r.Text, FolderTextOrder)
            .ToList();
        InboxFolderRows = Rows(s => s.Handling == FolderHandling.Inbox);
        // 2026-11-14: 登録したフォルダーのすぐ下に加えて、メディアの対象フォルダーのすぐ下の @tmp も出す（どの深さの @tmp も新着の整理）。
        // 2026-11-20 フリーズ対策 #3: あるかどうかは裏で確かめる（前はここで 1 つずつ問い合わせていて、止まっている HDD が回り出すまで画面が止まっていた）。
        // 確かめ終わるまでは前に確かめた結果で出し、変わっていたら出し直す
        var online = _roots.Where(r => r.CurrentPath is not null).ToDictionary(r => r.Root.Id, r => r.CurrentPath!);
        // 2026-11-22: ルートのすぐ下の @tmp は、メディアの対象フォルダーか新着の整理のフォルダーのあるルートだけ（R18 にしただけのフォルダーは走査しないので出さない）
        var candidates = online.Keys.Where(IsScanTargetRoot).Select(id => new MediaFolder(id, ""))
            .Concat(_media.SelectMany(m => m.Folders))
            .Where(f => online.ContainsKey(f.RootId))
            .Select(f => new MediaFolder(f.RootId, f.RelativePath.Length == 0 ? FolderPolicyResolver.TempFolderName
                : f.RelativePath.TrimEnd('\\') + "\\" + FolderPolicyResolver.TempFolderName))
            .Distinct()
            .Select(f => (Folder: f, Path: System.IO.Path.Combine(online[f.RootId], f.RelativePath)))
            .ToList();
        ShowTempFolderRows(candidates.Select(c => c.Folder));
        R18FolderRows = Rows(s => s.AgeRating == AgeRating.R18);
        _tempFoldersTask = CheckTempFoldersAsync(candidates);
    }

    /// <summary>候補の @tmp のうち、あると確かめたものを「新着の整理」の自動の一覧に出す（手で足したフォルダーと同じものは出さない）。</summary>
    private void ShowTempFolderRows(IEnumerable<MediaFolder> candidates)
    {
        var manual = InboxFolderRows.Select(r => r.Folder).ToHashSet();
        AutoInboxFolderRows = candidates
            .Where(f => _tempFolders.Contains(f) && !manual.Contains(f))
            .Select(f => new FolderListRow(f, DescribeMediaFolder(f)))
            .OrderBy(r => r.Text, FolderTextOrder)
            .ToList();
    }

    /// <summary>@tmp の候補があるかを裏で確かめ、前と変わっていたら一覧を出し直す（あとから始めた確かめが先に済んだら、古い結果は捨てる）。</summary>
    private async Task CheckTempFoldersAsync(IReadOnlyList<(MediaFolder Folder, string Path)> candidates)
    {
        var version = ++_tempFoldersVersion;
        var found = await _drives.QueryAsync(() => candidates.Where(c => SafeDirectoryExists(c.Path)).Select(c => c.Folder).ToHashSet());
        if (version != _tempFoldersVersion || found.SetEquals(_tempFolders))
            return;
        _tempFolders = found;
        ShowTempFolderRows(candidates.Select(c => c.Folder));
    }

    private static bool SafeDirectoryExists(string path)
    {
        try
        {
            return System.IO.Directory.Exists(path);
        }
        catch (Exception ex) when (ex is System.IO.IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    [RelayCommand]
    private Task AddInboxFolder() => AddFolderSettingAsync("新着の整理にするフォルダーを選ぶ",
        s => s with { Handling = FolderHandling.Inbox }, "新着の整理にしました（中の新しい作品が左の「新着の整理」に出ます）", asScanTarget: true);

    [RelayCommand]
    private Task RemoveInboxFolder(FolderListRow? row) => ChangeFolderSettingAsync(row?.Folder,
        s => s with { Handling = null }, "新着の整理をやめました（扱いは親フォルダーに従います）");

    /// <summary>
    /// R18 にするフォルダーを足す。2026-11-22 ユーザー指摘「年齢区分でR18にしてるだけのフォルダが走査対象になってたり登録フォルダになってたりと変」:
    /// 年齢区分を付けるだけで、メディアの対象フォルダーにはせず、走査もしない（前は登録の外のフォルダーを基本メディアの対象に入れて走査していた）。
    /// </summary>
    [RelayCommand]
    private Task AddR18Folder() => AddFolderSettingAsync("R18 にするフォルダーを選ぶ",
        s => s with { AgeRating = AgeRating.R18 }, "既定の年齢区分を R18 にしました（中の作品に受け継がれます）", asScanTarget: false);

    [RelayCommand]
    private Task RemoveR18Folder(FolderListRow? row) => ChangeFolderSettingAsync(row?.Folder,
        s => s with { AgeRating = null }, "既定の年齢区分を親フォルダーに従うようにしました");

    private async Task AddFolderSettingAsync(string title, Func<FolderSetting, FolderSetting> change, string message, bool asScanTarget)
    {
        // 2026-11-21: 複数選べる（1 つずつ同じように付ける）
        foreach (var path in _dialogs.PickFolders(title))
            await AddFolderSettingAtAsync(path, change, message, asScanTarget);
    }

    /// <summary>
    /// フォルダーに設定を付ける。登録の外のフォルダーは、設定を覚える場所として裏で登録する（v0.62.0）。
    /// asScanTarget（新着の整理）なら基本メディアにも出して走査する。そうでなければ（R18。2026-11-22 から）メディアの対象にせず、走査もしない
    /// （どのメディアの対象フォルダーでも新着の整理でもないので、「登録したフォルダー」の一覧にも出ず、すべて再走査でも読まない）。
    /// </summary>
    private async Task AddFolderSettingAtAsync(string path, Func<FolderSetting, FolderSetting> change, string message, bool asScanTarget)
    {
        var folder = ToMediaFolder(path);
        RegisterFolderResult? registered = null;
        if (folder is null)
        {
            if (await RegisterFolderAsync(path, addToBuiltinMedia: asScanTarget) is not { Root: { } root } result)
                return;
            registered = result;
            folder = new MediaFolder(root.Id, result.RelativePath);
        }
        await ChangeFolderSettingAsync(folder, change, message);
        if (asScanTarget && registered is { IsNew: true, Root: { } newRoot })
        {
            var status = StatusText;
            await ScanRootsAsync([newRoot.Id]);
            StatusText = $"{status}。足したフォルダーを走査しました";
        }
    }

    /// <summary>フォルダーに直接付けた設定を変えて読み直す（作品ごとに付けた年齢区分はそのまま）。</summary>
    internal async Task ChangeFolderSettingAsync(MediaFolder? folder, Func<FolderSetting, FolderSetting> change, string message)
    {
        if (folder is null)
            return;
        await Task.Run(() =>
        {
            var own = _library.GetFolderPolicies().Own(folder.RootId, folder.RelativePath)
                      ?? new FolderSetting(folder.RootId, folder.RelativePath, null, null);
            _library.SetFolderSetting(change(own));
        });
        StatusText = $"「{DescribeMediaFolder(folder)}」: {message}";
        // 2026-11-17: そのフォルダーの作品とフォルダーの設定だけを読み直す（前はライブラリ全体を読み直していた）。
        // フォルダーを登録したばかりなら（ルートが増えた）、全体を読み直す
        await MergeAsync(new WorksChange { Folders = [(folder.RootId, [folder.RelativePath])], Policies = true, Roots = true });
        await OfferRemoveUnusedRootsAsync([folder.RootId]); // v0.62.0: 新着の整理・R18 をやめて、どこにも使われなくなった登録
    }
}
