using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using MediaShelf.Core.Catalog;

namespace MediaShelf.App.ViewModels;

// ---- 検索欄のタグの候補（2026-11-13 ユーザー希望「タグボタンは消して検索できるようにしよう。検索するときは予測変換でタグ一覧を出してみてほしい。
// ２文字以上入力で出すとかどう？」）----
// 前は絞り込みバーの「タグ」ボタンのメニューに、今の項目のタグ（実データで 1 万個を超える）を全部並べていて、押すと重かった。
// 検索欄に 2 文字以上入れたら、名前にその文字を含むタグを作品の多い順に少しだけ出す。選ぶと「含む」、「除く」を押すと「除く」の札にして、検索欄は空にする。
public sealed partial class ShellViewModel
{
    /// <summary>候補を出し始める文字数。</summary>
    public const int TagSuggestMinLength = 2;

    /// <summary>一度に出す候補の数。</summary>
    public const int TagSuggestLimit = 12;

    /// <summary>検索欄の下に出すタグの候補（今の項目のタグ。前方一致を先に、作品の多い順）。</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasTagSuggestions))]
    public partial IReadOnlyList<TagFilterRow> TagSuggestions { get; private set; } = [];

    public bool HasTagSuggestions => TagSuggestions.Count > 0;

    /// <summary>検索欄の文字からタグの候補を作り直す（2 文字未満・指定済みのタグは出さない）。</summary>
    private void RefreshTagSuggestions(string? text)
    {
        var typed = TagNames.Key(text ?? "");
        if (typed.Length < TagSuggestMinLength)
        {
            if (TagSuggestions.Count > 0)
                TagSuggestions = [];
            return;
        }
        // TagFilters は作品の多い順なので、前方一致・途中の一致に分けて順を保つ
        var prefix = new List<TagFilterRow>();
        var middle = new List<TagFilterRow>();
        foreach (var tag in TagFilters)
        {
            if (tag.State != TagFilterState.None)
                continue;
            var at = tag.Key.IndexOf(typed, StringComparison.Ordinal);
            if (at == 0)
                prefix.Add(tag);
            else if (at > 0 && middle.Count < TagSuggestLimit)
                middle.Add(tag);
            if (prefix.Count >= TagSuggestLimit)
                break;
        }
        TagSuggestions = [.. prefix.Concat(middle).Take(TagSuggestLimit)];
    }

    /// <summary>候補を閉じる（Esc・検索欄から離れたとき）。</summary>
    public void CloseTagSuggestions()
    {
        if (TagSuggestions.Count > 0)
            TagSuggestions = [];
    }

    /// <summary>候補を選んだ: そのタグを含む作品だけにし、検索欄を空にする。</summary>
    [RelayCommand]
    private void PickTagSuggestion(TagFilterRow? tag) => ApplyTagSuggestion(tag, TagFilterState.Include);

    /// <summary>候補の「除く」: そのタグの作品を除き、検索欄を空にする。</summary>
    [RelayCommand]
    private void ExcludeTagSuggestion(TagFilterRow? tag) => ApplyTagSuggestion(tag, TagFilterState.Exclude);

    private void ApplyTagSuggestion(TagFilterRow? tag, TagFilterState state)
    {
        if (tag is null)
            return;
        tag.State = state;
        TagSuggestions = [];
        if (SearchText is { Length: > 0 })
        {
            SearchText = ""; // これで一覧を作り直す（新しいタグの条件で）
            NotifyFilterState();
        }
        else
            OnFiltersChanged();
    }

    /// <summary>絞り込みバーの札を押した: 含む ⇔ 除く を切り替える。</summary>
    [RelayCommand]
    private void ToggleTagFilterState(TagFilterRow? tag)
    {
        if (tag is null || tag.State == TagFilterState.None)
            return;
        tag.State = tag.State == TagFilterState.Include ? TagFilterState.Exclude : TagFilterState.Include;
        OnFiltersChanged();
    }
}
