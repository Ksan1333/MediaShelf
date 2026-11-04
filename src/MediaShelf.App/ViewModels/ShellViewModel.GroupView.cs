using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using MediaShelf.App.Services;

namespace MediaShelf.App.ViewModels;

// 一覧の少しずつの表示とグループの見せ方（v0.58.0。仮 UI）
// - 少しずつ: 最初は ShownPageSize 枚だけ並べ、下までスクロールしたら（または「さらに表示」で）次を足す。
//   切り替え（左の一覧・検索・フォルダーの移動・グループ）で最初の枚数に戻す。作品の更新（お気に入りなど）では戻さない
// - グループの見せ方: 見出しで分ける（今まで）・見出しを畳んで並べる・フォルダーにまとめる。「グループなし」は GroupBy.None
public sealed partial class ShellViewModel
{
    /// <summary>一度に足すカードの数。</summary>
    public const int ShownPageSize = 200;

    private int _shownLimit = ShownPageSize;

    private ObservableCollection<GalleryItem>? _listSource;

    /// <summary>フォルダーにまとめたときに、中に入っているグループ（一番上なら null）。</summary>
    private string? _openGroup;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(GroupDisplayLabel))]
    public partial GroupDisplay GroupDisplay { get; set; }

    partial void OnGroupDisplayChanged(GroupDisplay value)
    {
        _toggledGroups.Clear();
        _openGroup = null;
        if (_applyingView)
            return; // 項目の切り替え中（このあと一覧を作り直す）
        ResetShown();
        ApplyGrouping();
        RememberView();
        SaveSettings();
    }

    public string GroupDisplayLabel => GroupDisplay switch
    {
        GroupDisplay.Collapsed => "見出しを畳んで並べる",
        GroupDisplay.Folders => "フォルダーにまとめる",
        _ => "見出しで分ける",
    };

    [RelayCommand]
    private void SetGroupDisplay(GroupDisplay display) => GroupDisplay = display;

    /// <summary>見出しで分ける（畳んで並べるも）ときだけ、一覧に見出しを入れる。</summary>
    private bool IsSectionGrouped => IsGrouped && GroupDisplay != GroupDisplay.Folders;

    /// <summary>見出しが畳まれているか。畳んで並べるでは既定で畳み、見出しを押したものだけ開く。</summary>
    private bool IsGroupCollapsed(string label) => (GroupDisplay == GroupDisplay.Collapsed) != _toggledGroups.Contains(label);

    /// <summary>まとめたグループの中を見ている。</summary>
    public bool IsInGroup => _openGroup is not null;

    public string OpenGroupLabel => _openGroup is { Length: > 0 } label ? label : _openGroup is null ? "" : "（なし）";

    /// <summary>まだ並べていないカードがある。</summary>
    public bool HasMoreToShow => Rows.Count > 0 && Rows[^1] is MoreRow;

    /// <summary>最初の枚数に戻す（次の BuildRows で使う）。</summary>
    private void ResetShown() => _shownLimit = ShownPageSize;

    /// <summary>下までスクロールした・「さらに表示」: 次の ShownPageSize 枚を足す。</summary>
    [RelayCommand]
    private void ShowMore()
    {
        if (IsGridView ? !HasMoreToShow : _listSource is null || _listSource.Count >= Items.Count)
            return;
        var from = _shownLimit;
        _shownLimit += ShownPageSize;
        if (IsGridView)
            BuildRows();
        else if (_listSource is not null)
        {
            foreach (var item in Items.Skip(from).Take(ShownPageSize))
                _listSource.Add(item);
        }
    }

    /// <summary>選んだ作品がまだ並んでいなければ、そこまで並べる（受信箱の「次へ」など）。</summary>
    private void EnsureShown(GalleryItem? item)
    {
        if (item is null || Items.Count <= _shownLimit)
            return;
        var index = IndexOfItem(item);
        if (index < _shownLimit)
            return;
        while (_shownLimit <= index)
            _shownLimit += ShownPageSize;
        if (IsGridView)
            BuildRows();
        else
            BuildListItems();
    }

    private int IndexOfItem(GalleryItem item)
    {
        for (var i = 0; i < Items.Count; i++)
        {
            if (ReferenceEquals(Items[i], item))
                return i;
        }
        return -1;
    }

    /// <summary>グループごとに 1 枚のカードを作る（並びは今のグループの順）。</summary>
    private List<GalleryItem> BuildGroupCards()
    {
        var cards = new List<GalleryItem>();
        foreach (var group in Works.GroupBy(r => r.GroupLabel))
        {
            var items = group.ToList();
            cards.Add(new GroupCard(group.Key, items.Count, items.Sum(r => r.Work.SizeBytes),
                _effectiveGroupBy == GroupBy.Kind ? items[0].Kind : null, items[0]));
        }
        return cards;
    }

    /// <summary>まとめたグループに入る（ダブルクリック・Enter）。</summary>
    private void OpenGroup(string label)
    {
        _openGroup = label;
        ResetShown();
        SelectedItem = null;
        ApplyGrouping();
    }

    /// <summary>グループから出る（戻るボタン・Backspace・Alt+← / ↑）。出たら、そのグループのカードを選ぶ。</summary>
    [RelayCommand]
    private void CloseGroup()
    {
        if (_openGroup is not { } label)
            return;
        _openGroup = null;
        ResetShown();
        SelectedItem = null;
        ApplyGrouping();
        if (Items.OfType<GroupCard>().FirstOrDefault(c => c.Label == label) is { } card)
        {
            EnsureShown(card);
            SelectedItem = card;
        }
    }
}
