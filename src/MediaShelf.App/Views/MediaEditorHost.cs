using System.Windows;
using System.Windows.Controls;
using MediaShelf.App.ViewModels;

namespace MediaShelf.App.Views;

/// <summary>
/// 設定の「メディア」の行の下の欄（2026-11-12。前は別の窓）。IsOpen（行の IsEditing）になったら、そのときの値で MediaEditor を作って入れ、
/// 閉じたら捨てる（次に開くときは今の値から）。保存・やめるで畳む。窓に出していないとき（画面の書き出し）も動くよう、バインドだけで動かす。
/// </summary>
public sealed class MediaEditorHost : Border
{
    public static readonly DependencyProperty IsOpenProperty = DependencyProperty.Register(
        nameof(IsOpen), typeof(bool), typeof(MediaEditorHost), new PropertyMetadata(false, (d, _) => ((MediaEditorHost)d).Update()));

    public static readonly DependencyProperty ShellProperty = DependencyProperty.Register(
        nameof(Shell), typeof(ShellViewModel), typeof(MediaEditorHost), new PropertyMetadata(null, (d, _) => ((MediaEditorHost)d).Update()));

    public bool IsOpen
    {
        get => (bool)GetValue(IsOpenProperty);
        set => SetValue(IsOpenProperty, value);
    }

    public ShellViewModel? Shell
    {
        get => (ShellViewModel?)GetValue(ShellProperty);
        set => SetValue(ShellProperty, value);
    }

    public MediaEditorHost()
    {
        DataContextChanged += (_, _) => Update();
    }

    private void Update()
    {
        Visibility = IsOpen ? Visibility.Visible : Visibility.Collapsed;
        if (!IsOpen)
        {
            Child = null;
            return;
        }
        if (Child is not null || DataContext is not MediaRow row || Shell is not { } shell || shell.BeginMediaEdit(row) is not { } session)
            return;
        var editor = new MediaEditor(session.Initial, session.Defaults, session.Validate, session.Options);
        editor.Cancelled += () => Close(shell, session.MediaId);
        editor.Saved += async value =>
        {
            editor.IsEnabled = false; // 保存（登録・走査）の間は押せない
            try
            {
                if (await shell.ApplyMediaEditAsync(session, value))
                    Close(shell, session.MediaId);
            }
            finally
            {
                editor.IsEnabled = true;
            }
        };
        Child = editor;
        Dispatcher.BeginInvoke(() =>
        {
            if (!ReferenceEquals(Child, editor) || !IsLoaded)
                return;
            BringIntoView();
            editor.FocusName();
        }, System.Windows.Threading.DispatcherPriority.Loaded);
    }

    private static void Close(ShellViewModel shell, string mediaId)
    {
        foreach (var row in shell.MediaRows.Where(r => r.Media.Id == mediaId))
            row.IsEditing = false;
    }
}
