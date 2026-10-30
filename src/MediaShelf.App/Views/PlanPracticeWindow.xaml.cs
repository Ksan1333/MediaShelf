using System.Windows;
using System.Windows.Input;
using MediaShelf.App.ViewModels;

namespace MediaShelf.App.Views;

/// <summary>ガイド 6 章の練習（v0.45.0）。受信箱と同じく 1〜3 のキーで計画に積み、Delete で計画から外す。</summary>
public partial class PlanPracticeWindow : Window
{
    public PlanPracticeWindow(PlanPracticeViewModel practice)
    {
        InitializeComponent();
        DataContext = practice;
        PreviewKeyDown += (_, e) =>
        {
            var key = e.Key switch
            {
                Key.D1 or Key.NumPad1 => 1,
                Key.D2 or Key.NumPad2 => 2,
                Key.D3 or Key.NumPad3 => 3,
                _ => 0,
            };
            if (key == 0)
                return;
            practice.PlanCommand.Execute(key);
            e.Handled = true;
        };
    }
}
