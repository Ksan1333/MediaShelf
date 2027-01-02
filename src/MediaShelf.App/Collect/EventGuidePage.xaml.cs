using System.IO;
using System.Windows;
using System.Windows.Controls;
using MediaShelf.App.ViewModels;
using MediaShelf.Collecting;

namespace MediaShelf.App.Collect;

/// <summary>ガイドの 1 ページへのリンク。</summary>
internal sealed record GuideLink(string Label, string Note, string Url);

/// <summary>リンクのまとまり（今の回・前の回と読みもの）。</summary>
internal sealed record GuideLinkSection(string Heading, IReadOnlyList<GuideLink> Links);

/// <summary>
/// 「イベント › お役立ち情報」の画面。ガイドのページへのリンクだけを並べ、いつものブラウザーで開く。
/// 「読み直す」で保存するページは、即売会の企業ブースの一覧（<see cref="ComikeCompanies"/>）と、スマホ（MediaShelf Go）が読む。
/// </summary>
public sealed partial class EventGuidePage : UserControl
{
    private readonly ShellViewModel shell;
    private readonly Action<string> openUrl;
    private readonly Func<IGuideBrowser?> createBrowser;
    private GuideIndex index = GuideIndex.Empty;
    private CancellationTokenSource? reading;
    private (int Done, int Total) progress;
    private int version;

    /// <param name="openUrl">外のブラウザーで開く。</param>
    /// <param name="createBrowser">サイトを読むブラウザー（使えなければ null）。</param>
    internal EventGuidePage(ShellViewModel shell, Action<string> openUrl, Func<IGuideBrowser?> createBrowser)
    {
        (this.shell, this.openUrl, this.createBrowser) = (shell, openUrl, createBrowser);
        InitializeComponent();
        TitleText.Text = $"コミケのガイド（{EventGuideFinder.SiteName}）";
        shell.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName != nameof(ShellViewModel.IsEventGuidePage))
                return;
            if (shell.IsEventGuidePage) _ = ReloadAsync();
            else reading?.Cancel(); // 画面を離れた: 読むのをやめる（ブラウザーは、見えていないと眠る）
        };
        _ = ReloadAsync();
    }

    /// <summary>リンクの一覧を、保存した目次から読み直す。</summary>
    internal async Task ReloadAsync()
    {
        var mine = ++version;
        if (shell.EventGuide is not { } files)
            return;
        var saved = await Task.Run(files.Load);
        if (mine != version || !shell.IsEventGuidePage)
            return;
        index = saved;
        shell.ShowEventGuideCount(index);
        Sections.ItemsSource = SectionsOf(index);
        ShowProgress();
    }

    /// <summary>並べるリンク。入口のページは、まだ読んでいなくても出す。</summary>
    internal static IReadOnlyList<GuideLinkSection> SectionsOf(GuideIndex index)
    {
        List<GuideLink> now = [.. index.Pages.Where(p => !p.IsOld).Select(LinkOf)], old = [.. index.Pages.Where(p => p.IsOld).Select(LinkOf)];
        if (!index.Pages.Any(p => p.Url.TrimEnd('/') == EventGuideFinder.HubUrl.TrimEnd('/')))
            now.Insert(0, new("総合ガイド", index.Pages.Count == 0 ? "「読み直す」を押すと、入場・企業ブース・持ち物などのページも並びます" : "ガイドの入口", EventGuideFinder.HubUrl));
        return [.. new GuideLinkSection[] { new("今の回", now), new("前の回・読みもの", old) }.Where(s => s.Links.Count > 0)];
    }

    private static GuideLink LinkOf(GuideEntry page) =>
        new(page.Label, string.Join("　", new[] { page.Title == page.Label ? "" : page.Title, page.Updated is { } at ? $"{at.LocalDateTime:M/d} 更新" : "" }.Where(t => t.Length > 0)), page.Url);

    /// <summary>読んでいる途中・読めなかった。</summary>
    private void ShowProgress()
    {
        var busy = reading is not null;
        BrowserPane.Visibility = busy ? Visibility.Visible : Visibility.Collapsed;
        Reader.Visibility = busy ? Visibility.Collapsed : Visibility.Visible;
        BrowserText.Text = progress.Total > 0 && progress.Done >= progress.Total ? "絵を保存しています…"
            : progress.Total > 0 ? $"読んでいます（{progress.Done} / {progress.Total} ページ）" : "サイトを開いています。確認の画面が出たら、答えてください。";
        ErrorText.Text = index.Error;
        ErrorText.Visibility = index.Error.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void OnOpenLink(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is GuideLink link)
            openUrl(link.Url);
    }

    private void OnRead(object sender, RoutedEventArgs e) => _ = ReadNowAsync();

    private void OnStopReading(object sender, RoutedEventArgs e) => reading?.Cancel();

    /// <summary>サイトをこの画面に開いて、全部のページを読み直す。やめたら、前のまま。</summary>
    internal async Task ReadNowAsync()
    {
        if (reading is not null || shell.EventGuide is not { } files)
            return;
        if (createBrowser() is not { } browser)
        {
            shell.StatusText = "ブラウザーの準備がまだです。「集める › サイト」を一度開くと、読めるようになります。";
            return;
        }
        using var stop = reading = new CancellationTokenSource();
        progress = default;
        BrowserHost.Child = browser.View;
        ShowProgress();
        var said = "お役立ち情報を読むのをやめました。";
        try
        {
            var report = new Progress<(int, int)>(p => { progress = p; if (reading == stop) ShowProgress(); });
            var result = await Task.Run(() => new EventGuideFinder(files, browser).ReadAsync(report, stop.Token));
            said = result.Error.Length > 0 ? "お役立ち情報：" + result.Error : "お役立ち情報を読み直しました。";
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            said = "お役立ち情報を保存できませんでした：" + ex.Message;
        }
        finally
        {
            reading = null;
            BrowserHost.Child = null;
            browser.Dispose();
        }
        shell.StatusText = said;
        await ReloadAsync();
        ShowProgress();
    }
}
