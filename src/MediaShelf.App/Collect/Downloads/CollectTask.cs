using MediaShelf.Collecting;
using System.ComponentModel;

namespace MediaShelf.App.Collect.Downloads;

/// <summary>
/// 「全部保存」で、作者（ユーザー）のページを巡って作品を集めている途中の仕事。ダウンロードの一覧の上に出す。
/// 集め終わって保存を確定すると、作品はふつうのダウンロードとして順番待ちに入る。
/// </summary>
public sealed class CollectTask(string source, string url, string name) : INotifyPropertyChanged
{
    int page, count;
    bool confirming;

    public event PropertyChangedEventHandler? PropertyChanged;

    public string Source { get; } = source;
    /// <summary>集めている作者のページの URL。</summary>
    public string Url { get; } = url;
    public string Name { get; } = name;
    internal CancellationTokenSource Cancellation { get; } = new();

    public string Title => $"「{Name}」の作品を集めています";
    public string SourceName => Sources.DisplayName(Source);
    public string SiteColor => DownloadJob.ColorOf(Source);

    /// <summary>集めた作品の数を確かめてもらっている（確認の窓を出している）か、その順番を待っている。</summary>
    public bool Confirming { get => confirming; set { confirming = value; Notify(nameof(Confirming), nameof(Detail), nameof(StateLabel)); } }

    public void Report(int page, int count)
    {
        this.page = page;
        this.count = count;
        Notify(nameof(Detail));
    }

    /// <summary>「Pawchive・3ページ目・120件」など。</summary>
    public string Detail => Confirming ? $"{SourceName}・{count}件見つかりました（確認待ち）"
        : page == 0 ? $"{SourceName}・ページを開いています" : $"{SourceName}・{page}ページ目・{count}件";

    public string StateLabel => Confirming ? "確認待ち" : "集め中";

    /// <summary>集めるのを中止する。</summary>
    public void Cancel()
    {
        try { Cancellation.Cancel(); } catch (ObjectDisposedException) { }
    }

    void Notify(params string[] names)
    {
        foreach (var n in names) PropertyChanged?.Invoke(this, new(n));
    }
}
