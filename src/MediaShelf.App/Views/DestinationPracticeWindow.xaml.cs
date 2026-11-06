using System.Windows;
using System.Windows.Input;
using MediaShelf.App.ViewModels;

namespace MediaShelf.App.Views;

/// <summary>ガイド「受信箱」の練習（v0.79.0）。入れる先のボタンですぐ移し、Delete でごみ箱へ（受信箱と同じ）。</summary>
public partial class DestinationPracticeWindow : Window
{
    public DestinationPracticeWindow(DestinationPracticeViewModel practice)
    {
        InitializeComponent();
        DataContext = practice;
        PreviewKeyDown += (_, e) =>
        {
            if (e.Key != Key.Delete)
                return;
            practice.DeleteCommand.Execute(null);
            e.Handled = true;
        };
    }
}
