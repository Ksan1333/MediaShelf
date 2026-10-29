using CommunityToolkit.Mvvm.Input;
using MediaShelf.Core.Catalog;
using MediaShelf.Core.Platform;

namespace MediaShelf.App.ViewModels;

// 受信箱（§5.10。P3-1）。フォルダー設定で「受信箱」にしたフォルダーの、まだ確認していない作品を並べ、
// 1 件ずつ 残す（K）・ごみ箱へ（Del）・次へ（→）と続けて仕分ける。
// 「残す」は確認済みの印を付けるだけで、ファイルは動かさない（2026-10-29 ユーザー決定。フォルダーへの仕分けは P4 の移動で行う）。
public sealed partial class ShellViewModel
{
    public bool IsInboxPage => SelectedNav?.IsInbox == true;

    /// <summary>「残す」（K）: 確認済みにして受信箱から外し、次の作品を選ぶ。複数選択中は選択中の作品すべて。</summary>
    [RelayCommand]
    private async Task KeepAsync(WorkRow? row)
    {
        var targets = TargetsOf(row).Where(t => t.Work.IsInInbox).ToList();
        if (targets.Count == 0)
            return;
        var next = FirstIndexOf(targets.Select(t => t.Work.Id).ToHashSet());
        var works = targets.Select(t => t.Work).ToList();
        await Task.Run(() => _library.SetReviewed(works, DateTime.UtcNow));
        StatusText = targets.Count > 1
            ? $"{targets.Count:N0} 件を確認済みにしました（ファイルはそのままです）"
            : $"「{targets[0].Title}」を確認済みにしました（ファイルはそのままです）";
        await RefreshWorksAsync(works.Select(w => w.Id).ToHashSet());
        SelectNextInInbox(next);
    }

    /// <summary>右クリックの「受信箱に戻す」: 確認済みの印を外す（受信箱のフォルダーの作品だけ）。</summary>
    [RelayCommand]
    private async Task ReturnToInboxAsync(WorkRow? row)
    {
        var targets = TargetsOf(row).Where(t => t.CanReturnToInbox).ToList();
        if (targets.Count == 0)
            return;
        var works = targets.Select(t => t.Work).ToList();
        await Task.Run(() => _library.SetReviewed(works, null));
        StatusText = targets.Count > 1 ? $"{targets.Count:N0} 件を受信箱に戻しました" : $"「{targets[0].Title}」を受信箱に戻しました";
        await RefreshWorksAsync(works.Select(w => w.Id).ToHashSet());
    }

    /// <summary>「次へ」（→）: 今の作品はそのままにして、次の作品を選ぶ。</summary>
    [RelayCommand]
    private void SkipToNext()
    {
        var works = Works;
        if (works.Count == 0)
            return;
        var index = SelectedItem is WorkRow current ? IndexOf(works, current) : -1;
        if (index + 1 >= works.Count)
        {
            StatusText = "受信箱の最後の作品です";
            return;
        }
        SelectedItem = works[index + 1];
    }

    /// <summary>「ごみ箱を開く」（§5.13）: エクスプローラーでごみ箱を出す。完全削除はユーザーがそこで行う。</summary>
    [RelayCommand]
    private void OpenRecycleBin()
    {
        if (_opener.OpenRecycleBin() != OpenResult.Opened)
            StatusText = "ごみ箱を開けませんでした";
    }

    /// <summary>外す作品のうち、一覧で最初の位置（外したあとに同じ位置の作品を選ぶため）。</summary>
    private int FirstIndexOf(IReadOnlySet<string> ids)
    {
        for (var i = 0; i < Works.Count; i++)
        {
            if (ids.Contains(Works[i].Work.Id))
                return i;
        }
        return -1;
    }

    /// <summary>受信箱で作品を外した（残す・ごみ箱へ）あと、同じ位置の作品を選んで続けて仕分けられるようにする。</summary>
    private void SelectNextInInbox(int index)
    {
        if (!IsInboxPage || index < 0 || Works.Count == 0)
            return;
        SelectedItem = Works[Math.Min(index, Works.Count - 1)];
        OnSelectionChanged();
    }

    /// <summary>受信箱のフォルダーがあるか（受信箱の画面の説明に使う）。</summary>
    public bool HasInboxFolders => _allWorks.Any(w => w.Policy.Handling == FolderHandling.Inbox);
}
