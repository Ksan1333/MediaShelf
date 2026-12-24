using CommunityToolkit.Mvvm.Input;
using MediaShelf.App.Services;
using MediaShelf.Core.Catalog;
using MediaShelf.Core.Model;

namespace MediaShelf.App.ViewModels;

// ---- 新着の整理のまとめ方（2026-11-24 ユーザー希望「メディア別でわけるか作者別で分けるかフォルダ別で分けるか選べるようにして。（上の menu、右メニューから）」）----
// メディア別: 今までどおりメディアのカード（v1.15.0）。カードに入ると、入れる先もそのメディアのフォルダーだけになる。
// 作者別: 作者のフォルダーのカード（「作者^名前」のフォルダー。ファンサイトの @tmp の下は作者のフォルダー）。作者が分からない作品は「作者なし」。
// フォルダー別: 作品の入っているフォルダーのカード（名前はフォルダーの名前。同じ名前のフォルダーがほかにもあれば、メディアのフォルダーからの道筋）。
// メディア別のカードの中は分けずに並べる（2026-11-24 ユーザー指摘「何選んでも作者でグループ化されてる？」）。
// カードに入ると中の作品が並ぶ（ほかの一覧の「フォルダーにまとめる」と同じ）。選んだまとめ方は設定（InboxGrouping）に覚える。
// 上の帯の切り替えボタンと、一覧の右クリック（並べ替えのボタンのメニューも同じ）の「まとめ方」から選ぶ。
public sealed partial class ShellViewModel
{
    private InboxGrouping _inboxGrouping = InboxGrouping.Media;

    /// <summary>新着の整理を作者別・フォルダー別でまとめている（メディアのカードを使わない）。</summary>
    private bool IsInboxCustomGrouping => IsInboxPage && !IsTagJump && _inboxGrouping != InboxGrouping.Media;

    public bool IsInboxByMedia => _inboxGrouping == InboxGrouping.Media;

    public bool IsInboxByAuthor => _inboxGrouping == InboxGrouping.Author;

    public bool IsInboxByFolder => _inboxGrouping == InboxGrouping.Folder;

    /// <summary>右上のグループのボタンに出すまとめ方の名前（2026-11-27。切り替えはグループのメニューの先頭）。</summary>
    public string InboxGroupingName => _inboxGrouping switch { InboxGrouping.Author => "作者別", InboxGrouping.Folder => "フォルダー別", InboxGrouping.Tag => "タグ別", _ => "メディア別" };

    /// <summary>新着の整理のまとめ方を変える（value は media / author / folder / tag）。</summary>
    [RelayCommand]
    private void SetInboxGrouping(string? value)
    {
        var next = value switch
        {
            "author" => InboxGrouping.Author,
            "folder" => InboxGrouping.Folder,
            "tag" => InboxGrouping.Tag, // 2026-11-27
            _ => InboxGrouping.Media,
        };
        if (next == _inboxGrouping)
            return;
        _inboxGrouping = next;
        OnPropertyChanged(nameof(IsInboxByMedia));
        OnPropertyChanged(nameof(IsInboxByAuthor));
        OnPropertyChanged(nameof(IsInboxByFolder));
        OnPropertyChanged(nameof(InboxGroupingName));
        RaiseCardGrouping();
        SaveSettings();
        if (!IsInboxPage)
            return;
        // まとめ方を変えたら、いちばん上（カードの一覧）から
        _openGroup = null;
        _openMedia = null;
        _inboxStayOnCards = false;
        ApplyFilter();
    }

    /// <summary>
    /// 作者別のカードの名前: ファンサイトの @tmp の下の作者のフォルダー、「作者^名前」のフォルダー、作品の作者（名前から読んだ作者、なければサークル。
    /// カードの 2 行目と同じ）の順。どれもなければ「作者なし」。
    /// </summary>
    private static string InboxAuthorOf(WorkRow row) =>
        AutoGrouping.InboxAuthorLabel(row.Work.SourcePath, row.Work.Unit == WorkUnit.Folder)
        ?? AuthorFolders.Find(row.Work.SourcePath)?.Name
        ?? (row.Author is { Length: > 0 } author ? author : "作者なし");

    /// <summary>フォルダーの名前ごとに、その名前のフォルダー（作品の親フォルダーの道筋）がいくつあるか。Shared は、別のドライブなど 2 つ以上の登録にある道筋。</summary>
    private static (Dictionary<string, int> Names, HashSet<string> Shared) InboxFolderNames(IEnumerable<WorkRow> rows)
    {
        var parents = rows.Select(r => (r.Work.RootId, Parent: (System.IO.Path.GetDirectoryName(r.Work.SourcePath) ?? "").ToUpperInvariant())).Distinct().Select(p => p.Parent)
            .GroupBy(p => p, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.Count(), StringComparer.OrdinalIgnoreCase);
        return (parents.Keys.GroupBy(FolderName, StringComparer.OrdinalIgnoreCase).ToDictionary(g => g.Key, g => g.Count(), StringComparer.OrdinalIgnoreCase),
            parents.Where(p => p.Value > 1).Select(p => p.Key).ToHashSet(StringComparer.OrdinalIgnoreCase));
    }

    /// <summary>フォルダー別のカードの名前: 作品の入っているフォルダーの名前（同じ名前のフォルダーがほかにもあれば道筋。前は「ライブラリ › … 」の道筋で、カードでは頭しか見えなかった）。</summary>
    private static string InboxFolderOf(WorkRow row, (Dictionary<string, int> Names, HashSet<string> Shared) folders)
    {
        var parent = System.IO.Path.GetDirectoryName(row.Work.SourcePath) ?? "";
        var name = FolderName(parent);
        if (folders.Shared.Contains(parent))
            return row.LocationLabel; // 別のドライブなどの同じ場所（1 枚にまとめると、消す・移すときに両方が動く）
        return folders.Names.TryGetValue(name, out var count) && count > 1 ? parent.Replace("\\", " › ") : name;
    }

    private static string FolderName(string parent) => parent.Length == 0 ? "（いちばん上）" : System.IO.Path.GetFileName(parent);
}
