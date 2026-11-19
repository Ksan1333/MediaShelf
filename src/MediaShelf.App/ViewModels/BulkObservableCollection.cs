using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;

namespace MediaShelf.App.ViewModels;

/// <summary>
/// 中身をまとめて入れ替えられる ObservableCollection（2026-11-19）。1 万個のタグを 1 つずつ Add すると、そのたびに知らせが飛ぶ。
/// ReplaceAll は中身を入れ替えてから、知らせを 1 回（Reset）だけ出す。
/// </summary>
public sealed class BulkObservableCollection<T> : ObservableCollection<T>
{
    public BulkObservableCollection()
    {
    }

    public BulkObservableCollection(IEnumerable<T> items) : base(items)
    {
    }

    /// <summary>中身を items に入れ替える（知らせは 1 回）。</summary>
    public void ReplaceAll(IEnumerable<T> items)
    {
        CheckReentrancy();
        Items.Clear();
        foreach (var item in items)
            Items.Add(item);
        OnPropertyChanged(new PropertyChangedEventArgs(nameof(Count)));
        OnPropertyChanged(new PropertyChangedEventArgs("Item[]"));
        OnCollectionChanged(new NotifyCollectionChangedEventArgs(NotifyCollectionChangedAction.Reset));
    }
}
