using System.Collections.ObjectModel;
using System.Windows.Input;

namespace MediaShelf.App.ViewModels;

/// <summary>進んでいる作業（「裏の作業」。<see cref="ActivitiesViewModel"/>）の窓口。StatusText は、終わった・失敗したなどの知らせだけに使う。</summary>
public partial class ShellViewModel
{
    public ActivitiesViewModel Running { get; } = new();

    public ObservableCollection<StatusActivity> Activities => Running.Items;

    public bool HasActivities => Running.HasItems;

    /// <summary>「裏の作業」に出ている作業（閉じるまで残る知らせと、サイトでの調べものは入れない）。</summary>
    internal IEnumerable<StatusActivity> WorkActivities => Running.Items.Where(a => !a.IsNotice && !a.IsLookup);

    public StatusActivity BeginActivity(string text, ICommand? cancel = null, ICommand? open = null, string? openTip = null) => Running.Begin(text, cancel, open, openTip);

    public void EndActivity(StatusActivity activity) => Running.End(activity);
}
