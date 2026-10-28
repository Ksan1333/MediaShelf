using System.Windows;
using MediaShelf.App.Diagnostics;
using MediaShelf.App.Views;

namespace MediaShelf.App;

public partial class App : Application
{
    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        if (!SnapshotOptions.TryParse(e.Args, out var options, out var error))
        {
            Console.Error.WriteLine(error);
            Shutdown(2);
            return;
        }

        if (options is null)
        {
            MainWindow = new MainWindow();
            MainWindow.Show();
            return;
        }

        // --render-snapshot: ウィンドウを作らずに画面を PNG に書き出して終了する（§7.3）
        try
        {
            SnapshotRenderer.RenderToPng(new ShellView(), options.Width, options.Height, options.Scale, options.OutputPath);
            Shutdown(0);
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine(ex);
            Shutdown(1);
        }
    }
}
