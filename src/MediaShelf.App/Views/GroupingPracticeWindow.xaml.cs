using System.Windows;
using MediaShelf.App.ViewModels;

namespace MediaShelf.App.Views;

/// <summary>ガイド「作品のまとめ方」「一覧のグループ」の練習（v0.75.0）。操作はチェックと札だけ（キーはない）。</summary>
public partial class GroupingPracticeWindow : Window
{
    public GroupingPracticeWindow(GroupingPracticeViewModel practice)
    {
        InitializeComponent();
        DataContext = practice;
    }
}
