using System.Windows;
using MediaShelf.App.ViewModels;
using MediaShelf.Collecting;
using MediaShelf.Core.Catalog;
using MediaShelf.Core.Model;

namespace MediaShelf.App.Collect.Creators;

// 作者の登録・編集・削除・統合。集めるの記録を書き換えたら、どの窓の一覧も読み直す。
internal sealed partial class CreatorDesk
{
    /// <summary>登録した人を、棚で見せたいとき（作者の名前。読み直した一覧が出たら見せる）。</summary>
    public event Action<string>? Revealed;

    /// <summary>新しい作者を登録する。</summary>
    public void Add(string? name = null)
    {
        if (CreatorDialog.Add(Owner(), Store, null, name, open: shell.OpenAuthorByName) is { } saved)
            Registered(saved, reveal: true);
    }

    /// <summary>まだ登録していない人を登録する。名前と、保存の記録から分かったアカウントを、登録の窓に入れておく。</summary>
    public void Register(ArtistRow row)
    {
        var account = row.Found is { } found ? CreatorAccounts.FromId(found.Source, found.AccountId) : null;
        if (CreatorDialog.Add(Owner(), Store, account, row.Name, open: shell.OpenAuthorByName) is { } saved)
            Registered(saved, reveal: false); // 続けて次の人を登録できるよう、棚は動かさない
    }

    private void Registered(SavedCreator saved, bool reveal)
    {
        if (Store.GetCreators().Find(c => c.Id == saved.Id) is not { } c)
            return;
        Say((saved.Joined ? $"「{c.Name}」に足しました。" : $"「{c.Name}」を作者に登録しました。") + "ほかのサイトを探しています…");
        tools.Avatars.LookUp([c.Id], ask: true);
        tools.Mover.Request(c.Id); // 集めるで保存した作品を、作者のフォルダーへ移す
        if (reveal)
            Revealed?.Invoke(c.Name);
        tools.RaiseChanged();
        shell.RestartShopNews(); // この作者の店を探す
        shell.RestartEvents(); // 出る即売会も探す
        _ = shell.LoadShootsAsync(); // 撮影会の日程とも突き合わせる
    }

    /// <summary>裏で作者のアカウントを足した（店を見つけた）。どの窓の一覧も読み直す。</summary>
    internal void AccountsChanged() => tools.RaiseChanged();

    /// <summary>確かめる窓（作者別を開いていない窓から呼ばれて、窓が分からないこともある）。</summary>
    private MessageBoxResult Ask(string text, string title, MessageBoxButton buttons, MessageBoxImage image) =>
        Owner() is { } owner ? MessageBox.Show(owner, text, title, buttons, image) : MessageBox.Show(text, title, buttons, image);

    /// <summary>
    /// サイトの作者ページから登録する。もう登録してあるアカウントなら、その人のページを出す。
    /// </summary>
    /// <param name="cosplayer">ページの名前かプロフィールに、コスプレをする人だと書いてあった（「コスプレ」のタグを入れておく）。</param>
    public void RegisterFromPage(string url, string? title, bool cosplayer = false)
    {
        if (CreatorAccounts.Parse(url) is not { } account)
        {
            Say("作者のページを開いてから押してください。");
            return;
        }
        if (Store.FindCreatorByAccount(account.Source, account.AccountId) is { } found)
        {
            shell.OpenAuthorByName(found.Name);
            Say($"このアカウントは「{found.Name}」に登録済みです。");
            return;
        }
        if (account.Source == Sources.Web
            && Ask($"このページは、対応しているサイトの作者ページとして見分けられませんでした。\n\n{account.Url}\n\nこのページの URL をそのままアカウントとして登録しますか？",
                "MediaShelf - 作者に登録", MessageBoxButton.OKCancel, MessageBoxImage.Question) != MessageBoxResult.OK)
            return;
        if (CreatorDialog.Add(Owner(), Store, account, CreatorAccounts.GuessName(title, account), tags: cosplayer ? [Cosplay.Tag] : null, open: shell.OpenAuthorByName) is { } saved)
            Registered(saved, reveal: false);
    }

    public void Edit(ArtistRow row)
    {
        if (row.Data is not { } c || CreatorDialog.Edit(Owner(), Store, c, shell.OpenAuthorByName) is not { Id: var id })
            return;
        var name = Store.GetCreators().Find(x => x.Id == id)?.Name ?? c.Name;
        Say("作者の登録内容を保存しました。");
        tools.Mover.Request(id); // 名前やアカウントが変わったら、作品を作者のフォルダーへ移し直す
        if (Store.GetCreators().Find(x => x.Id == id) is { LinksChecked: false }) // アカウントを変えた
            tools.Avatars.LookUp([id], ask: true);
        if (name != c.Name)
        {
            _ = shell.MoveAuthorPlaceAsync(c.Name, name);
            if (shell.IsAuthorPageOf(c.Name))
                shell.OpenAuthorByName(name);
        }
        tools.RaiseChanged();
        shell.RestartShopNews(); // 名前・サークル名・別名義が変わっていれば、店を探し直す
        shell.RestartEvents();
    }

    /// <summary>名前で店のサークルを探し、選んだものを作者のアカウントに足す（次から新作を見る）。</summary>
    public void FindShops(ArtistRow row)
    {
        if (row.Data is not { } c)
            return;
        var owners = new Dictionary<(string, string), CreatorSummary>();
        foreach (var creator in Store.GetCreators())
            foreach (var account in creator.Accounts)
                if (Shops.Find(account.Url) is { } at)
                    owners.TryAdd(at, creator);
        var picked = shell.FindShops(c.Name, ShopSeeker.Of(c).Names,
            circle => Shops.Find(circle.Url) is { } at && owners.TryGetValue(at, out var owner) ? owner.Id == c.Id ? "登録済み" : $"「{owner.Name}」に登録済み" : null, openUrl);
        if (picked.Count == 0)
            return;
        var added = Store.AddFoundCreatorAccounts(c.Id, picked.Select(p => CreatorAccounts.Parse(p.Url)).OfType<AccountRef>(), chosen: true);
        if (added.Count == 0)
        {
            Say("登録できませんでした。ほかの作者に登録してあるか、作者が削除されています。");
            return;
        }
        Say($"「{c.Name}」に店を {added.Count:N0} つ登録しました。" + (shell.CheckShopNews ? "次に新しい品が出たら、ホームに出します。" : "新作の知らせは、設定の「集める」で止めてあります。"));
        tools.RaiseChanged();
        shell.RestartShopNews();
    }

    public void Delete(ArtistRow row)
    {
        if (row.Data is not { } c)
            return;
        if (Ask($"「{c.Name}」の作者の登録を削除しますか？\n（アカウントの登録が消えます。保存した作品・作者のフォルダー・保存の記録は消えません）",
                "MediaShelf", MessageBoxButton.OKCancel, MessageBoxImage.Question) != MessageBoxResult.OK)
            return;
        Store.DeleteCreator(c.Id);
        tools.Avatars.Forget(c.Id);
        Say($"「{c.Name}」の登録を削除しました。");
        if (row.LocalCount == 0 && shell.IsAuthorPageOf(c.Name))
            shell.ShowNavPage(ShellViewModel.AuthorsLabel); // 手元の作品もない人は、もう出すものがない
        tools.RaiseChanged();
    }

    public void ToggleFavorite(ArtistRow row)
    {
        if (row.Data is not { } c)
            return;
        Store.SetCreatorFavorite(c.Id, !c.Favorite);
        Say(c.Favorite ? $"「{c.Name}」をお気に入りから外しました。" : $"「{c.Name}」をお気に入りにしました。");
        tools.RaiseChanged();
    }

    /// <summary>棚の並びで、その名前の人の前（-1）・次（1）の人。端・棚にいない人なら null。</summary>
    public ArtistRow? Neighbor(string name, int step) => Book.FindByName(name) is { } row ? Neighbor(row, step) : null;

    /// <summary>棚の並びで、前（-1）・次（1）の人。端なら null。</summary>
    public ArtistRow? Neighbor(ArtistRow row, int step)
    {
        for (var i = 0; i < Book.Shown.Count; i++)
        {
            if (Book.Shown[i].Key == row.Key)
                return i + step >= 0 && i + step < Book.Shown.Count ? Book.Shown[i + step] : null;
        }
        return null;
    }

    public void RefetchAvatar(ArtistRow row)
    {
        if (row.Data is not { } c)
            return;
        if (c.Accounts.Count == 0)
        {
            Say("アカウントが登録されていないので、アイコンを探せません。作者の登録を編集して、URL を足してください。");
            return;
        }
        tools.Avatars.Refetch(c);
        Say($"「{c.Name}」のアイコンを、アカウントのページから探しています…（見つかると変わります）");
    }

    // ───────────── 統合（2026-11-13 ユーザー希望「アーティストを統合できるようにしたい。（アーティストの紐づけも統合。）」）─────────────

    /// <summary>
    /// ほかの作者と 1 人にまとめる。確認画面で相手と向き（矢印のボタン）を選ぶ。まとめるのは:
    /// ライブラリの「作者^名前」のフォルダー（中の作品のタグ・お気に入りなどはそのまま）、集めるの登録（アカウント・タグ・メモ）、
    /// 保存先にある保存済みの作品（作者のフォルダーへ移す）。
    /// </summary>
    /// <param name="with">相手の作者（作者のページの「1 人にまとめる…」から）。</param>
    public async Task MergeAsync(ArtistRow row, long? with = null)
    {
        var others = MergePartners(row);
        if (others.Count == 0)
            return;
        // 「同じ人かも」の絞り込みで見ていれば、同じまとまりの作者を相手の候補にする
        var partner = with is null ? null : others.Find(r => r.Data?.Id == with);
        if (partner is null && row.Data is { } mine && CreatorReview.SameGroups([.. Book.People.Where(r => r.IsRegistered).Select(r => r.Data!)]) is { } groups
            && groups.TryGetValue(mine.Id, out var group))
            partner = others.Find(r => r.Data is { } d && groups.TryGetValue(d.Id, out var g) && g == group);
        if (ArtistMergeDialog.Show(Owner(), row, others, partner, DescribeMerge) is not { } choice)
            return;
        var (from, into) = choice;
        Say($"「{from.Name}」を「{into.Name}」に統合しています…");
        var plan = shell.PlanAuthorFolderMerge(from.Local?.Key, into.Local?.Key, into.Name);
        var problems = new List<string>(await shell.MergeAuthorFoldersAsync(plan));
        long? keptId = null;
        try
        {
            await Task.Run(() =>
            {
                foreach (var step in plan)
                    if (step.FromFull is { } fromFull && step.IntoFull is { } intoFull)
                        Store.MoveAssetFolder(fromFull, intoFull); // 保存した作品の場所の記録も書き換える
            });
            if (from.Data is { } a && into.Data is { } b)
            {
                await Task.Run(() => Store.MergeCreators(a.Id, b.Id));
                tools.Avatars.Forget(a.Id);
                keptId = b.Id;
            }
            else if (from.Data is { } only)
            {
                await Task.Run(() => Store.RenameCreator(only.Id, into.Name)); // 先がフォルダーだけの作者: 登録を先の名前にしてつなぐ
                keptId = only.Id;
            }
            else
                keptId = into.Data?.Id;
        }
        catch (Exception ex) when (ex is InvalidOperationException or ArgumentException or Microsoft.Data.Sqlite.SqliteException)
        {
            problems.Add($"登録をまとめられませんでした：{ex.Message}");
        }
        if (keptId is { } id)
            tools.Mover.Request(id); // ライブラリの外の保存先にある保存済みの作品も、残る作者のフォルダーへ移す
        await shell.MoveAuthorPlaceAsync(from.Name, into.Name);
        if (shell.IsAuthorPageOf(from.Name))
            shell.OpenAuthorByName(into.Name);
        tools.RaiseChanged();
        Say($"「{from.Name}」を「{into.Name}」に統合しました{(problems.Count == 0 ? "" : "（一部できなかったことがあります）")}。");
        if (problems.Count > 0)
            Ask("統合しましたが、次のことはできませんでした。\n\n" + string.Join("\n", problems.Take(20)),
                "作者の統合", MessageBoxButton.OK, MessageBoxImage.Warning);
    }

    /// <summary>プロフィールのアカウントがほかの作者に登録してあったが、別の人だった（もう知らせない）。</summary>
    public void NotSame(ArtistRow row)
    {
        if (row.Data is not { } c)
            return;
        Store.DismissElsewhere(c.Id);
        Say($"「{c.Name}」とは別の人にしました。");
        tools.RaiseChanged();
    }

    private List<ArtistRow> MergePartners(ArtistRow row) => [.. Book.People.Where(r => r.Key != row.Key).OrderBy(r => r.Name, NaturalStringComparer.Instance)];

    /// <summary>画面画像用（--dialog artist-merge）: name の作者を一覧の次の作者へまとめる確認画面を作る。flip なら向きを入れ替える。</summary>
    internal Window DemoMergeDialog(string name, bool flip)
    {
        var row = Book.People.First(r => r.Name == name);
        var others = MergePartners(row);
        var window = ArtistMergeDialog.Create(null, row, others, others.FirstOrDefault(), DescribeMerge, out _, out var turn);
        if (flip)
            turn();
        return window;
    }

    /// <summary>確認画面に出す、統合で行うこと。</summary>
    private List<string> DescribeMerge(ArtistRow from, ArtistRow into)
    {
        var lines = new List<string>();
        if (from.Data is { } a)
            lines.Add(into.Data is not null
                ? $"登録：「{from.Name}」のアカウント {a.Accounts.Count:N0} 件・タグ・メモを「{into.Name}」へ移し、「{from.Name}」の登録を消します（アカウントにつながる作品の記録も一緒に移ります）"
                : $"登録：「{from.Name}」の登録の名前を「{into.Name}」にします（アカウント {a.Accounts.Count:N0} 件はそのまま）");
        foreach (var step in shell.PlanAuthorFolderMerge(from.Local?.Key, into.Local?.Key, into.Name))
            lines.Add("フォルダー：" + step.Text + (step.RootPath is null ? "（ドライブが接続されていないので、今回はできません）" : ""));
        if (from.LocalCount > 0)
            lines.Add($"手元の作品 {from.LocalCount:N0} 件は、タグ・お気に入りなどをそのままに「{into.Name}」の作品になります");
        if (from.Data is { SavedCount: > 0 } saved)
            lines.Add($"保存先にある保存済みの作品（{saved.SavedCount:N0} 件）は、「{into.Name}」の作者のフォルダーへ移します");
        if (lines.Count == 0)
            lines.Add("まとめるものはありません（一覧から「" + from.Name + "」がなくなるだけです）");
        lines.Add("ファイルは消しません。先に同じ名前のファイル・フォルダーがあるものは、移さずに残します");
        return lines;
    }
}
