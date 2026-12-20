using System.Windows;
using MediaShelf.App.Services;

namespace MediaShelf.App.Views;

/// <summary>鍵付きのコレクションの PIN を聞く・決める。合うかは Submit が裏で確かめる。</summary>
public partial class PinDialog : Window
{
    internal const int Shortest = 4;

    private readonly PinRequest _request;
    private bool _busy;

    public PinDialog(PinRequest request)
    {
        _request = request;
        InitializeComponent();
        Heading.Text = request.Heading;
        Message.Text = request.Message;
        OkButton.Content = request.ConfirmText;
        Notes.ItemsSource = request.Notes;
        Again.Visibility = request.IsNew ? Visibility.Visible : Visibility.Collapsed;
        ForgotButton.Visibility = request.IsNew ? Visibility.Collapsed : Visibility.Visible;
        OnChanged(this, null);
        Loaded += (_, _) => Pin.Focus();
    }

    public PinAnswer Answer { get; private set; }

    private void OnChanged(object sender, RoutedEventArgs? e)
    {
        ErrorText.Text = _request.IsNew && PinAgain.Password.Length > 0 && !Pin.Password.StartsWith(PinAgain.Password, StringComparison.Ordinal) ? "2 つが違います" : "";
        OkButton.IsEnabled = !_busy && (_request.IsNew ? Pin.Password.Length >= Shortest && PinAgain.Password == Pin.Password : Pin.Password.Length > 0);
    }

    private async void OnOk(object sender, RoutedEventArgs e)
    {
        if (_busy)
            return;
        _busy = true;
        OkButton.IsEnabled = false;
        string? error;
        try
        {
            error = await _request.Submit(Pin.Password);
        }
        catch (System.Data.Common.DbException ex)
        {
            error = "確かめられませんでした: " + ex.Message;
        }
        _busy = false;
        if (error is null)
        {
            Answer = PinAnswer.Ok;
            Close();
            return;
        }
        Pin.Clear();
        OnChanged(this, null);
        ErrorText.Text = error;
        Pin.Focus();
    }

    private void OnForgot(object sender, RoutedEventArgs e)
    {
        Answer = PinAnswer.Forgot;
        Close();
    }
}
