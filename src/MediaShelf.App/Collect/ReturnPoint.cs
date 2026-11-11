using MediaShelf.Collecting;
using System.Text.Json;
using System.Windows;
using Microsoft.Web.WebView2.Core;

namespace MediaShelf.App.Collect;

/// <summary>
/// ほかの画面（作者の画面など）から開いたページで、「戻る」を押したら開いた元の画面に戻すための記録。
/// 開いた最初のページ（ブラウザの履歴の項目）を覚えておき、そこより前には戻らず元の画面に切り替える。
/// 開いたあとに進んだページでは、いつもどおりページを戻る。
/// </summary>
public sealed class ReturnPoint(Func<CoreWebView2?> core)
{
    Action? onReturn;
    int? entryId;
    bool waiting;

    /// <summary>戻り先があるか（「〇〇に戻る」ボタンを出す）。</summary>
    public bool Armed => onReturn != null;

    /// <summary>戻り先の名前（ボタンの文字に使う）。</summary>
    public string Label { get; private set; } = "";

    /// <summary>戻り先が変わったとき（ボタンの表示を変えるため）。</summary>
    public event Action? Changed;

    /// <summary>これから開くページの戻り先を決める（ページを開く前に呼ぶ）。</summary>
    public void Arm(string label, Action onReturn)
    {
        this.onReturn = onReturn;
        Label = label;
        entryId = null;
        waiting = true;
        Changed?.Invoke();
    }

    /// <summary>戻り先を忘れる（ほかの方法でページを開いたときや、画面を離れたとき）。</summary>
    public void Clear()
    {
        if (onReturn is null) return;
        onReturn = null;
        entryId = null;
        waiting = false;
        Changed?.Invoke();
    }

    /// <summary>ページを読み終えたとき。戻り先を決めたあとの最初のページを、開いた最初のページとして覚える。</summary>
    public async void OnNavigationCompleted()
    {
        if (!waiting) return;
        waiting = false;
        if (await HistoryAsync() is { } h && h.Current >= 0 && h.Current < h.Ids.Count) entryId = h.Ids[h.Current];
    }

    /// <summary>
    /// 「戻る」を押したとき。開いた最初のページ（かそれより前）にいれば元の画面に戻して true。
    /// それより先のページにいれば false（呼んだ側がいつもどおりページを戻る）。
    /// </summary>
    public async Task<bool> TryReturnAsync()
    {
        if (onReturn is null) return false;
        if (entryId is { } id && await HistoryAsync() is { } h)
        {
            var at = h.Ids.IndexOf(id);
            if (at >= 0 && h.Current > at) return false;
        }
        var back = onReturn;
        Clear();
        back();
        return true;
    }

    /// <summary>「〇〇に戻る」ボタンを押したとき。どのページにいても元の画面に戻す。</summary>
    public void ReturnNow()
    {
        var back = onReturn;
        Clear();
        back?.Invoke();
    }

    /// <summary>ブラウザの履歴（項目の ID の並びと、いまの位置）。読めなければ null。</summary>
    async Task<(List<int> Ids, int Current)?> HistoryAsync()
    {
        if (core() is not { } c) return null;
        try
        {
            var json = await c.CallDevToolsProtocolMethodAsync("Page.getNavigationHistory", "{}");
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            var ids = root.GetProperty("entries").EnumerateArray().Select(e => e.GetProperty("id").GetInt32()).ToList();
            return (ids, root.GetProperty("currentIndex").GetInt32());
        }
        catch (Exception ex) when (ex is JsonException or KeyNotFoundException or InvalidOperationException or FormatException
            or System.Runtime.InteropServices.COMException)
        {
            return null;
        }
    }

    /// <summary>「〇〇に戻る」ボタンの表示。</summary>
    public Visibility ButtonVisibility => Armed ? Visibility.Visible : Visibility.Collapsed;
}
