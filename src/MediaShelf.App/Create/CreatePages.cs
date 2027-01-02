using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media.Imaging;
using MediaShelf.App.ViewModels;
using MediaShelf.Creating;

namespace MediaShelf.App.Create;

internal static class CreatePages
{
    public static ICreatePage Make(string name, ShellViewModel shell, CreateHub hub) => name switch
    {
        ShellViewModel.ResultsLabel => new ResultsPage(shell, hub),
        ShellViewModel.ModelsLabel => new ModelsPage(shell, hub),
        ShellViewModel.PromptsLabel => new PromptsPage(shell, hub),
        ShellViewModel.TrendsLabel => new TrendsPage(shell, hub),
        ShellViewModel.HeatLabel => new HeatPage(shell, hub),
        ShellViewModel.GuideLabel => new GuidePage(shell),
        _ => new GeneratePage(shell, hub),
    };

    public static readonly (string Id, string Label)[] BaseModels =
        [("illustrious", "Illustrious 系"), ("pony", "Pony 系"), ("sdxl", "SDXL"), ("flux", "Flux 系"), ("z_image", "Z-Image"), ("qwen_image", "Qwen-Image-2.1"), ("sd15", "SD 1.5")];

    public static string BaseLabel(string id) => BaseModels.FirstOrDefault(b => b.Id == id).Label ?? id;

    /// <summary>サイトに書かれたベースモデルの名前から、作るのベースモデルを選ぶ（Kiln の guessBase と同じ）。</summary>
    public static string GuessBase(string name)
    {
        var n = name.ToLowerInvariant();
        if (ModelFamilies.OfName(name) is (ModelFamily.ZImage or ModelFamily.QwenImage21) and var family)
            return family is ModelFamily.ZImage ? "z_image" : "qwen_image";
        return n.Contains("illustrious") || n.Contains("noob") ? "illustrious" : n.Contains("pony") ? "pony" : n.Contains("flux") ? "flux"
            : n.Contains("1.5") || n.Contains("sd 1") ? "sd15" : "sdxl";
    }

    /// <summary>
    /// 手持ちのモデルに合うベースモデル。付随情報に書いてあればそれ、なければ中身から見分けた系統。SDXL 系の中の Illustrious・Pony は中身では分からないので、
    /// フォルダーとファイルの名前で見る。1 つに決められなければ null。
    /// </summary>
    public static string? BaseOf(LocalModel model)
    {
        var (written, name) = (model.BaseModel.ToLowerInvariant(), model.Name.ToLowerInvariant());
        switch (model.Family)
        {
            case ModelFamily.ZImage: return "z_image";
            case ModelFamily.QwenImage21: return "qwen_image";
            case ModelFamily.Flux: return "flux";
            case ModelFamily.Sd15: return "sd15";
            case ModelFamily.Anima: return null; // 決まったベースモデルがない
        }
        if (written.Length > 0) // 書いてあるのに知らない系統（動画の Wan など）は、推測しない
            return model.Family is ModelFamily.Sdxl || written.Contains("sd 1") ? GuessBase(written) : null;
        return name.Contains("illustrious") || name.Contains("noob") ? "illustrious" : name.Contains("pony") ? "pony"
            : name.Split('/').SkipLast(1).Any(f => f.Contains("sdxl")) ? "sdxl" : null;
    }

    /// <summary>モデルを選んだときのベースモデル。1 つに決められないときは、系統が違うときだけ <paramref name="current"/> から変える。</summary>
    public static string BaseFor(LocalModel? model, string current) => model is null ? current
        : BaseOf(model) ?? (current is "illustrious" or "pony" or "sdxl" ? current : model.Family switch
        {
            ModelFamily.Sdxl => "sdxl",
            ModelFamily.Anima => "illustrious", // Anima もタグで書くモデル
            _ => current,
        });

    /// <summary>モデルの名前（フォルダーと拡張子を除く）。</summary>
    public static string Short(string? name) => name is null ? "" : System.IO.Path.GetFileNameWithoutExtension(name.Replace('\\', '/'));

    public static ContextMenu Menu(FrameworkElement target, bool atMouse = false) => new()
    {
        PlacementTarget = target, Placement = atMouse ? PlacementMode.MousePoint : PlacementMode.Bottom, Style = (Style)target.FindResource("DarkContextMenu"),
    };

    public static MenuItem Add(ItemsControl menu, string text, Action act, bool isChecked = false)
    {
        var item = new MenuItem { Header = text, IsChecked = isChecked };
        item.Click += (_, _) => act();
        menu.Items.Add(item);
        return item;
    }

    /// <summary>LoRA を選ぶメニュー（ジャンルごと。ON のものだけ）。</summary>
    /// <summary>
    /// LoRA を選ぶメニュー（ジャンルごと）。<paramref name="usable"/> を渡すと、選んだモデルで使えないものも、系統ごとに押せない形で下に出す
    /// （2026-12-22 ユーザー「LoRAを足すで１つしかでない」：隠すと、なぜ出ないのかが分からなかった）。
    /// </summary>
    public static void FillLoras(ItemsControl menu, IEnumerable<LocalModel> loras, Action<LocalModel> pick, Func<LocalModel, bool>? usable = null, ModelFamily? model = null)
    {
        var all = loras.Where(m => m is { Kind: "LORA", Archived: false }).ToList();
        var fits = usable is null ? all : all.Where(usable).ToList();
        static string Of(ModelFamily f) => ModelFamilies.Label(f) is var name && name.EndsWith('系') ? name + "の" : name + " の";
        if (usable is not null && fits.All(m => m.Family is null)) // 系統の分からないものは、どのモデルにも出すので、それしかないときも「合うものはない」と書く
            menu.Items.Add(new MenuItem { Header = (model is { } f ? $"{Of(f)}モデルに合うLoRAはありません" : "このモデルに合うLoRAはありません") + (fits.Count > 0 ? "（系統が分からないものだけ出しています）" : ""), IsEnabled = false });
        foreach (var group in fits.GroupBy(m => m.Genre ?? "そのほか").OrderBy(g => g.Key == "そのほか" ? 1 : 0).ThenBy(g => Array.IndexOf(LoraInfo.Genres, g.Key)))
        {
            var sub = new MenuItem { Header = $"{group.Key}（{group.Count():N0}）" };
            foreach (var m in group.OrderBy(m => m.Title, StringComparer.CurrentCultureIgnoreCase))
            {
                var item = Add(sub, m.Family is null && usable is not null ? $"{m.Title}（系統が分からない）" : m.Title, () => pick(m));
                if (m.Family is null && usable is not null)
                    item.ToolTip = "配布元の情報などからモデルの系統が分からないので、どのモデルでも出しています。合わないモデルでは効きません";
            }
            menu.Items.Add(sub);
        }
        var others = usable is null ? [] : all.Where(m => !usable(m) && m.Family is not null).GroupBy(m => m.Family!.Value).OrderByDescending(g => g.Count()).ToList();
        if (others.Count == 0)
            return;
        menu.Items.Add(new Separator());
        foreach (var group in others)
        {
            var sub = new MenuItem { Header = $"{Of(group.Key)}LoRA（{group.Count():N0}）・このモデルでは使えません" };
            if (menu.TryFindResource("SubtleTextBrush") is System.Windows.Media.Brush subtle)
                sub.Foreground = subtle;
            foreach (var m in group.OrderBy(m => m.Title, StringComparer.CurrentCultureIgnoreCase))
                sub.Items.Add(new MenuItem { Header = m.Title, IsEnabled = false });
            menu.Items.Add(sub);
        }
    }

    /// <summary>画像のファイルを選ぶ（エクスプローラーの窓）。</summary>
    public static string[] PickImages(bool many)
    {
        var dialog = new Microsoft.Win32.OpenFileDialog { Filter = "画像（PNG・JPEG・WebP）|*.png;*.jpg;*.jpeg;*.webp", Multiselect = many, Title = many ? "画像を選ぶ（いくつでも）" : "画像を選ぶ" };
        return dialog.ShowDialog() == true ? dialog.FileNames : [];
    }

    /// <summary>ファイルの絵（読めなければ null）。画面のスレッドの外で呼べる。</summary>
    public static BitmapSource? Picture(ShellViewModel shell, string path)
    {
        try { return shell.FilePicture(path); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or NotSupportedException or ArgumentException) { return null; }
    }

    /// <summary>画像の大きさ（読めなければ null）。</summary>
    public static (int Width, int Height)? SizeOf(string path)
    {
        try
        {
            using var stream = File.OpenRead(path);
            var frame = BitmapDecoder.Create(stream, BitmapCreateOptions.DelayCreation, BitmapCacheOption.None).Frames[0];
            return (frame.PixelWidth, frame.PixelHeight);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or NotSupportedException or ArgumentException or FileFormatException) { return null; }
    }

    /// <summary>絵をぼかすか（年齢の分からない絵なので、R-18 をぼかす設定ならぼかす。ダウンロードの画面と同じ）。</summary>
    public static System.Windows.Media.Effects.BlurEffect? Blur(ShellViewModel shell)
    {
        if (!shell.BlurEnabled || shell.BlurFrom > MediaShelf.Core.Model.AgeRating.R18)
            return null;
        var blur = new System.Windows.Media.Effects.BlurEffect { Radius = shell.BlurRadius, KernelType = System.Windows.Media.Effects.KernelType.Gaussian };
        blur.Freeze();
        return blur;
    }

    public static void OpenUrl(string url)
    {
        if (Uri.TryCreate(url, UriKind.Absolute, out var uri) && uri.Scheme is "https" or "http")
            Process.Start(new ProcessStartInfo(uri.AbsoluteUri) { UseShellExecute = true })?.Dispose();
    }

    /// <summary>フォルダー画面で開く。なければ false。</summary>
    public static async Task<bool> OpenFolderAsync(ShellViewModel shell, string folder)
    {
        if (!await Task.Run(() => System.IO.Directory.Exists(folder)))
            return false;
        shell.ShowFolder(folder);
        return true;
    }

    public static bool Copy(string text)
    {
        try { Clipboard.SetDataObject(text, true); return true; }
        catch (System.Runtime.InteropServices.ExternalException) { return false; }
    }

    /// <summary>写して、状態の行に出す文を返す。</summary>
    public static string CopyText(string text, string what) => Copy(text) ? $"{what}をコピーしました" : "コピーできませんでした（ほかのアプリがクリップボードを使っています）";

    public static string When(long seconds) => DateTimeOffset.FromUnixTimeSeconds(seconds).LocalDateTime.ToString("yyyy/M/d H:mm");
}
