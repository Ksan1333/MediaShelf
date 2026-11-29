using CommunityToolkit.Mvvm.Input;
using MediaShelf.Core.Platform;

namespace MediaShelf.App.ViewModels;

// 受信箱（§5.10。P3-1）。フォルダー設定で「受信箱」にしたフォルダーの、まだ確認していない作品を並べる。
// v0.79.0（2026-11-06 ユーザー決定）: 「残す」「次へ」「年齢区分」はなくし、選んだ作品を「入れる先」（メディアに登録したフォルダー）へすぐ移すか、
// ごみ箱へ移す（どちらも確認なしで一覧からすぐ外れる）。前の版で「残す」にした作品は、右クリックの「受信箱に戻す」で戻せる。
public sealed partial class ShellViewModel
{
    public bool IsInboxPage => SelectedNav?.IsInbox == true;

    /// <summary>右クリックの「受信箱に戻す」: 確認済みの印を外す（受信箱のフォルダーの作品だけ）。</summary>
    [RelayCommand]
    private async Task ReturnToInboxAsync(WorkRow? row)
    {
        var targets = TargetsOf(row).Where(t => t.CanReturnToInbox).ToList();
        if (targets.Count == 0)
            return;
        var works = targets.Select(t => t.Work).ToList();
        await Task.Run(() => _library.SetReviewed(works, null));
        StatusText = targets.Count > 1 ? $"{targets.Count:N0} 件を新着の整理に戻しました" : $"「{targets[0].Title}」を新着の整理に戻しました";
        await RefreshWorksAsync(works.Select(w => w.Id).ToHashSet());
    }

    /// <summary>
    /// 新着の整理の帯・一覧の右クリックの「確認済みにする」（2026-11-29 ユーザー回答「音声に関しては1で」。ADR 0013）: 集めるで保存した音声作品を
    /// 確かめたことにして、新着の整理から外す（ファイルは保存先に置いたまま。「新着の整理に戻す」で戻せる）。外したあとは、移したときと同じく
    /// 同じ位置の次の作品を選ぶ。音声はビューアで開かない（中身のメニューとミニプレーヤー）ので、ビューアの帯には置かない。
    /// </summary>
    [RelayCommand]
    private async Task MarkReviewedAsync(WorkRow? row)
    {
        var targets = TargetsOf(row).Where(t => t.CanMarkReviewed).ToList();
        if (targets.Count == 0)
            return;
        var works = targets.Select(t => t.Work).ToList();
        var ids = works.Select(w => w.Id).ToHashSet();
        var next = FirstIndexOf(ids);
        await Task.Run(() => _library.SetReviewed(works, _library.UtcNow()));
        StatusText = targets.Count > 1
            ? $"{targets.Count:N0} 件を確認済みにしました（新着の整理から外しました）"
            : $"「{targets[0].Title}」を確認済みにしました（新着の整理から外しました）";
        await RefreshWorksAsync(ids);
        SelectNextAfterRemoval(next);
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
        var works = ShownWorks;
        for (var i = 0; i < works.Count; i++)
        {
            if (ids.Contains(works[i].Work.Id))
                return i;
        }
        return -1;
    }

    /// <summary>
    /// 作品を外した（移す・ごみ箱へ）あと、同じ位置の作品を選んで続けて仕分けられるようにする（v1.4.0: 入っているグループの中で）。
    /// 2026-11-20（ユーザー希望「整理画面と同じような操作感」）: 新着の整理だけでなく、フォルダー・メディア別・作者別・タグ別でも同じ。
    /// ビューアを出している間は、ビューアが見ている作品を選ぶので変えない（2026-11-22: ギャラリーと並べて左のギャラリーで操作したときは選び、
    /// 右のビューアもその作品に移る）。選んだうち外さなかった作品（保管の作品・移せなかった作品）があれば、
    /// それを選んだままにする（外さなかったことが分かるように）。
    /// </summary>
    private void SelectNextAfterRemoval(int index)
    {
        var works = ShownWorks;
        if (index < 0 || works.Count == 0 || (IsMediaListVisible && !IsGalleryActive) || !IsGalleryPage || works.Any(w => w.IsSelected))
            return;
        SelectedItem = works[Math.Min(index, works.Count - 1)];
        OnSelectionChanged();
        // 2026-11-22 ユーザー指摘「削除したときに画面がその高さのままで、削除したファイルに追従しない」: 選んだ項目まで一覧をスクロールする
        RevealItemRequested?.Invoke(SelectedItem);
    }

    /// <summary>この項目が見える位置まで一覧をスクロールしてほしい（画面の側が受ける）。</summary>
    public event Action<GalleryItem>? RevealItemRequested;
}
