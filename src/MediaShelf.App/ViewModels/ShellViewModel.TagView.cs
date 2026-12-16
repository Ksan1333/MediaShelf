using CommunityToolkit.Mvvm.Input;
using MediaShelf.Core.Catalog;

namespace MediaShelf.App.ViewModels;

// ---- タグの画面（2026-11-12 ユーザー指摘「タグ別で開いてタグで開いてるのにメディア別とか表記が変になったり開き方が変になったりする」）----
// 前は、タグのカードを開くと「メディア別」の画面に移ってそのタグで絞り込んでいたので、題名・左の一覧・タブ・戻る先が「メディア別」になり、
// メディア別のしくみ（メディアのカード・グループ）が混ざって開き方も変わっていた。
// 作者の画面と同じく、タグの一覧の中の画面（NavItem.Host = タグの一覧。左の一覧には出さない）にする: 題名は「タグの一覧」、
// タブは「タグの一覧 › タグの名前」、戻る（← ・Backspace・Alt+←）はタグのカードへ。一覧は今までどおり平らに並べる。
public sealed partial class ShellViewModel
{
    /// <summary>設定の「タグの一覧を開く」（2026-12-16）。</summary>
    [RelayCommand]
    private void OpenTagList() => SelectedNav = _nav.First(n => n.IsTags);

    /// <summary>タグの一覧から、設定の「タグ」へ戻る（上の帯の「設定」・上へ・サイドバーの設定）。</summary>
    [RelayCommand]
    private void OpenTagSettings()
    {
        SelectedNav = _nav.First(n => n.IsSettings);
        SelectSettingsSection("タグ");
    }

    /// <summary>タグの画面の項目の名前の頭（ほかの項目の名前と重ならない。画面のタブが覚える）。</summary>
    public const string TagViewPrefix = "タグ^";

    /// <summary>タグの画面（1 つのタグの作品）を見ている。</summary>
    public bool IsTagView => SelectedNav is { Host: TagsLabel };

    /// <summary>タグの画面のタグの名前（タグの画面でなければ空）。</summary>
    private string TagViewName => IsTagView ? SelectedNav!.TabLabel ?? "" : "";

    /// <summary>タグの画面の項目。Label は「タグ^名前」、TabLabel が名前。そのタグ（表記の揺れはそろえて）の付いた作品。</summary>
    private static NavItem TagNav(string name)
    {
        var key = TagNames.Key(name);
        return new("", TagViewPrefix + name, "", w => w.Tags.Any(t => TagNames.Key(t) == key), Host: TagsLabel, TabLabel: name);
    }

    /// <summary>画面のタブが覚えた項目の名前（「タグ^名前」）からタグの画面の項目を作る。タグの画面でなければ null。</summary>
    private static NavItem? TagNavFromLabel(string label) =>
        label.StartsWith(TagViewPrefix, StringComparison.Ordinal) && label.Length > TagViewPrefix.Length ? TagNav(label[TagViewPrefix.Length..]) : null;

    /// <summary>タグの名前でタグの画面を開く（ほかのタグの絞り込みは外す）。</summary>
    public void OpenTagView(string name)
    {
        foreach (var filter in TagFilters)
            filter.State = TagFilterState.None;
        SelectedNav = TagNav(name);
    }

    /// <summary>タグのカードの右クリック「新しいタブで開く」。</summary>
    [RelayCommand]
    private void OpenTagInNewTab(TagItem? tag)
    {
        if (tag is not null)
            AddTab(new ScreenTab { NavLabel = TagViewPrefix + tag.Name });
    }

    /// <summary>タグの画面からタグのカードへ戻る。</summary>
    private void CloseTagView()
    {
        if (_nav.FirstOrDefault(n => n.IsTags) is { } tags)
            SelectedNav = tags;
    }
}
