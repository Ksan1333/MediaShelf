using Velopack;

namespace MediaShelf.App;

/// <summary>起動の入口。インストーラー（Velopack, ADR 0003）のフックを、WPF を起動する前に処理する。</summary>
public static class Program
{
    [STAThread]
    public static void Main()
    {
        // インストール・更新・アンインストール時に Velopack が渡す引数だけを処理する（通常の起動では何もしない）
        VelopackApp.Build().Run();

        var app = new App();
        app.InitializeComponent();
        app.Run();
    }
}
