using System.Windows.Threading;
using MediaShelf.App.ViewModels;
using MediaShelf.Collecting;
using Microsoft.Web.WebView2.Core;

namespace MediaShelf.App.Collect;

/// <summary>開いている作品のページから、品番のある動画の情報を読む段（docs/design/features/av-info.md）。段を出している間だけ、今のページの中を読む。</summary>
internal sealed partial class SitePage
{
    VideoInfoRequest? infoFor;
    DispatcherTimer? infoTimer;
    string? infoRead;
    bool infoReading;

    /// <summary>出している段（テスト用）。</summary>
    internal VideoInfoBar? InfoBar => InfoHost.Content as VideoInfoBar;

    /// <summary>ページから作品の情報を入れる段を出す（null なら消す）。</summary>
    internal void ShowInfo(VideoInfoBar? bar) => InfoHost.Content = bar;

    /// <summary>この作品の情報を、これから開くページで探す。</summary>
    internal void ReadInfoFor(VideoInfoRequest request)
    {
        (infoFor, infoRead) = (request, null);
        ShowPageInfo(request, null);
        // 中身をあとから書くページがあるので、読み込みの終わりだけでなく、開いている間は見直す
        infoTimer ??= new(TimeSpan.FromSeconds(1), DispatcherPriority.Background, (_, _) => _ = ReadInfoAsync(), Dispatcher);
        infoTimer.Start();
    }

    void StopInfo()
    {
        infoTimer?.Stop();
        (infoFor, infoRead) = (null, null);
        ShowInfo(null);
    }

    async Task ReadInfoAsync()
    {
        if (infoReading || infoFor is not { } request || !IsVisible || IsLoading || Core is not { } core)
            return;
        infoReading = true;
        try
        {
            // サイト自身のページ（前に見ていたページ）では読まない
            var read = IsSiteUrl(core.Source) ? "" : await core.ExecuteScriptAsync(VideoPages.Script);
            if (read == infoRead || infoFor != request)
                return;
            infoRead = read;
            ShowPageInfo(request, VideoPages.Parse(read));
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.Runtime.InteropServices.COMException) { } // ページが変わる途中。次の回で読む
        finally { infoReading = false; }
    }

    void ShowPageInfo(VideoInfoRequest request, VideoPage? page)
    {
        List<(string, string)> found = [];
        void Add(string name, string? value) { if (!string.IsNullOrEmpty(value)) found.Add((name, value)); }
        if (page is not null)
        {
            Add("題名", page.Title);
            Add("出演者", string.Join("、", page.Performers));
            Add("メーカー", page.Maker);
            Add("シリーズ", page.Series);
            Add("ジャンル", string.Join("、", page.Genres));
            Add("発売日", page.Date);
        }
        var note = page is null ? "作品のページを開くと、読めた情報がここに出ます。"
            : page.IsFor(request.Code) switch { false => $"このページの品番は「{page.Codes[0]}」です。作品の品番（{request.Code}）と違います。", null => "このページには品番がありません。題名を確かめてください。", _ => null };
        ShowInfo(new VideoInfoBar(request.Name, found, note)
        {
            Applied = () => { if (page is not null) _ = ApplyInfoAsync(request, page); },
            Closed = StopInfo,
        });
    }

    async Task ApplyInfoAsync(VideoInfoRequest request, VideoPage page)
    {
        if (await request.Apply(page) && infoFor == request)
            StopInfo();
    }
}
