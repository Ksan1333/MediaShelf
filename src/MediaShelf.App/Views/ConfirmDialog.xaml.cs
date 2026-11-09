using System.Windows;

namespace MediaShelf.App.Views;

public partial class ConfirmDialog : Window
{
    public ConfirmDialog(string heading, string message, IReadOnlyList<string> details, string confirmText)
    {
        InitializeComponent();
        Heading.Text = heading;
        Message.Text = message;
        DetailList.ItemsSource = details;
        OkButton.Content = confirmText;
        // v0.60.0: 消す・外す操作は赤いボタンにして、強調色の普通の操作と見分ける
        if (IsDestructive(confirmText))
            OkButton.Style = (Style)FindResource("DangerButton");
    }

    /// <summary>実行ボタンの言葉から、消す・外す操作かを見分ける（ごみ箱へ移動・完全に削除・登録を外す など）。</summary>
    public static bool IsDestructive(string confirmText) =>
        confirmText.Contains("削除", StringComparison.Ordinal) || confirmText.Contains("ごみ箱", StringComparison.Ordinal)
        || confirmText.Contains("外す", StringComparison.Ordinal) || confirmText.Contains("消す", StringComparison.Ordinal);

    private void OnOk(object sender, RoutedEventArgs e) => DialogResult = true;
}
