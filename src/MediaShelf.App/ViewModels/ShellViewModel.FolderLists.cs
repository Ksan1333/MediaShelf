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

    /// <summary>読み込んだフォルダー設定から 2 つの一覧を作る（外したルートのものは出さない）。</summary>
    private void RefreshFolderListRows()
    {
        UiActivity.Mark("RefreshFolderListRows"); // 2026-11-20 フリーズ対策の見張り（@tmp の有無を問い合わせる。#3）
        var known = _roots.Select(r => r.Root.Id).ToHashSet();
        List<FolderListRow> Rows(Func<FolderSetting, bool> match) => _policies.All
            .Where(s => known.Contains(s.RootId) && match(s))
            .Select(s => new MediaFolder(s.RootId, s.RelativePath))
            .Select(f => new FolderListRow(f, DescribeMediaFolder(f)))
            .OrderBy(r => r.Text, StringComparer.CurrentCultureIgnoreCase)
            .ToList();
        InboxFolderRows = Rows(s => s.Handling == FolderHandling.Inbox);
        var manual = InboxFolderRows.Select(r => r.Folder).ToHashSet();
        // 2026-11-14: 登録したフォルダーのすぐ下に加えて、メディアの対象フォルダーのすぐ下の @tmp も出す（どの深さの @tmp も新着の整理）
        var online = _roots.Where(r => r.CurrentPath is not null).ToDictionary(r => r.Root.Id, r => r.CurrentPath!);
        AutoInboxFolderRows = online.Keys.Select(id => new MediaFolder(id, ""))
            .Concat(_media.SelectMany(m => m.Folders))
            .Where(f => online.ContainsKey(f.RootId))
            .Select(f => new MediaFolder(f.RootId, f.RelativePath.Length == 0 ? FolderPolicyResolver.TempFolderName
                : f.RelativePath.TrimEnd('\\') + "\\" + FolderPolicyResolver.TempFolderName))
            .Distinct()
            .Where(f => SafeDirectoryExists(System.IO.Path.Combine(online[f.RootId], f.RelativePath)))
            .Where(f => !manual.Contains(f))
            .Select(f => new FolderListRow(f, DescribeMediaFolder(f)))
            .OrderBy(r => r.Text, StringComparer.CurrentCultureIgnoreCase)
            .ToList();
        R18FolderRows = Rows(s => s.AgeRating == AgeRating.R18);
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
        s => s with { Handling = FolderHandling.Inbox }, "新着の整理にしました（中の新しい作品が左の「新着の整理」に出ます）");

    [RelayCommand]
    private Task RemoveInboxFolder(FolderListRow? row) => ChangeFolderSettingAsync(row?.Folder,
        s => s with { Handling = null }, "新着の整理をやめました（扱いは親フォルダーに従います）");

    [RelayCommand]
    private Task AddR18Folder() => AddFolderSettingAsync("R18 にするフォルダーを選ぶ",
        s => s with { AgeRating = AgeRating.R18 }, "既定の年齢区分を R18 にしました（中の作品に受け継がれます）");

    [RelayCommand]
    private Task RemoveR18Folder(FolderListRow? row) => ChangeFolderSettingAsync(row?.Folder,
        s => s with { AgeRating = null }, "既定の年齢区分を親フォルダーに従うようにしました");

    private async Task AddFolderSettingAsync(string title, Func<FolderSetting, FolderSetting> change, string message)
    {
        if (_dialogs.PickFolder(title) is not { } path)
            return;
        // v0.62.0: 登録の外なら登録して（基本メディアにも出す）、設定を付けてから走査する
        var folder = ToMediaFolder(path);
        RegisterFolderResult? registered = null;
        if (folder is null)
        {
            if (await RegisterFolderAsync(path, addToBuiltinMedia: true) is not { Root: { } root } result)
                return;
            registered = result;
            folder = new MediaFolder(root.Id, result.RelativePath);
        }
        await ChangeFolderSettingAsync(folder, change, message);
        if (registered is { IsNew: true, Root: { } newRoot })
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
