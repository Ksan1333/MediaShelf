using CommunityToolkit.Mvvm.Input;
using MediaShelf.App.Services;
using MediaShelf.Core.Catalog;
using MediaShelf.Core.Model;

namespace MediaShelf.App.ViewModels;

// ---- 新着の整理のまとめ方（2026-11-24 ユーザー希望「メディア別でわけるか作者別で分けるかフォルダ別で分けるか選べるようにして。（上の menu、右メニューから）」）----
// メディア別: 今までどおりメディアのカード（v1.15.0）。カードに入ると、入れる先もそのメディアのフォルダーだけになる。
// 作者別: 作者のフォルダーのカード（「作者^名前」のフォルダー。ファンサイトの @tmp の下は作者のフォルダー）。作者が分からない作品は「作者なし」。
// フォルダー別: 作品の入っているフォルダーのカード。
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

    /// <summary>新着の整理のまとめ方を変える（value は media / author / folder）。</summary>
    [RelayCommand]
    private void SetInboxGrouping(string? value)
    {
        var next = value switch
        {
            "author" => InboxGrouping.Author,
            "folder" => InboxGrouping.Folder,
            _ => InboxGrouping.Media,
        };
        if (next == _inboxGrouping)
            return;
        _inboxGrouping = next;
        OnPropertyChanged(nameof(IsInboxByMedia));
        OnPropertyChanged(nameof(IsInboxByAuthor));
        OnPropertyChanged(nameof(IsInboxByFolder));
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
}
