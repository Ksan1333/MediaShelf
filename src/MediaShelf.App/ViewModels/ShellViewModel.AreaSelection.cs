using System.Windows.Input;

namespace MediaShelf.App.ViewModels;

// ドラッグで囲んで選ぶ（2026-12-17）。囲む形と場所は画面（WorkListPane.Marquee）が決め、ここは「どれを選んだことにするか」だけを持つ。
// エクスプローラーと同じく、何も押さなければ囲んだものだけ、Shift なら前の選択に足し、Ctrl なら囲んだものの選択を逆にする。
public sealed partial class ShellViewModel
{
    /// <summary>囲み始めたときに選んでいたもの（囲んでいないときは null）。</summary>
    private HashSet<GalleryItem>? _areaBase;

    /// <param name="before">押す前に選んでいたもの（詳細の一覧では、押したときにその行が選ばれるため）。</param>
    public void BeginAreaSelection(IEnumerable<GalleryItem> before) => _areaBase = [.. before];

    /// <summary>囲んでいる間: 印だけを変える（右の欄や入れる先は、離したときに 1 回だけ合わせる）。</summary>
    public void SelectArea(IReadOnlySet<GalleryItem> inside, ModifierKeys modifiers)
    {
        if (_areaBase is not { } before)
            return;
        ApplyArea(i => modifiers.HasFlag(ModifierKeys.Control) ? before.Contains(i) != inside.Contains(i)
            : inside.Contains(i) || modifiers.HasFlag(ModifierKeys.Shift) && before.Contains(i));
        OnPropertyChanged(nameof(SelectionCount));
        OnPropertyChanged(nameof(CountText));
    }

    /// <summary>離した。起点は、前の起点が残っていればそのまま、なければ選んだうちのいちばん上。</summary>
    public void EndAreaSelection()
    {
        if (_areaBase is null)
            return;
        _areaBase = null;
        var chosen = Items.Where(i => i.IsSelected).ToHashSet();
        SetAnchor(SelectedItem is { } now && chosen.Contains(now) ? now : Items.FirstOrDefault(chosen.Contains));
        ApplyArea(chosen.Contains); // 起点を変えると、詳細の一覧（ListView）がほかの選択を外すので、付け直す
        OnSelectionChanged();
    }

    /// <summary>やめた（Esc）: 囲む前の選択に戻す。</summary>
    public void CancelAreaSelection()
    {
        if (_areaBase is not { } before)
            return;
        ApplyArea(before.Contains);
        EndAreaSelection();
    }

    /// <summary>何もない所を押した: 選択をすべて外す。</summary>
    public void ClearSelection()
    {
        ClearSelectionFlags();
        SelectedItem = null;
        OnSelectionChanged();
    }

    private void ApplyArea(Func<GalleryItem, bool> selected)
    {
        var outer = _extendingSelection;
        _extendingSelection = true; // 印を変える間に、詳細の一覧が起点を入れ替えても、ほかの選択を外さない
        try
        {
            foreach (var item in Items)
            {
                if (item.IsSelected != selected(item))
                    item.IsSelected = !item.IsSelected;
            }
        }
        finally
        {
            _extendingSelection = outer;
        }
    }
}
