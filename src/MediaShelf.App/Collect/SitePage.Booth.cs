using System.Text.Json;
using System.Windows;
using MediaShelf.App.Collect.Downloads;
using MediaShelf.Collecting;

namespace MediaShelf.App.Collect;

/// <summary>BOOTH の画面：ライブラリに並ぶ商品を覚え、「買った商品を全部保存」で、選んだものを順番待ちに入れる（ADR 0027）。</summary>
internal sealed partial class SitePage
{
    /// <summary>買った商品から、保存するものを選んでもらう（テストで差し替える）。</summary>
    internal Func<Window?, IReadOnlyList<BoothItem>, int, IReadOnlyList<BoothItem>> PickBooth { get; set; } = BoothPickDialog.Show;

    /// <summary>ライブラリのページに並んでいる商品を覚える（保存は、この記録から始める）。</summary>
    void ReadCards(JsonElement cards)
    {
        var items = Booth.ParseCards(cards);
        store.RecordBooth(items);
        downloads.RecordBoothShops(items);
    }

    /// <summary>買った商品ともらったギフトを全部のページから集め、まだ保存していないものから選んでもらって、順番待ちに入れる。</summary>
    async Task SaveLibraryAsync()
    {
        const string Name = "買った商品", Caption = "MediaShelf - 買った商品を全部保存";
        var owner = Window.GetWindow(this);
        if (downloads.Collecting.FirstOrDefault(t => t.Source == source) is { } running)
        {
            if (MessageBox.Show(owner, "買った商品を集めている途中です。中止しますか？", Caption, MessageBoxButton.YesNo, MessageBoxImage.Question) == System.Windows.MessageBoxResult.Yes) running.Cancel();
            return;
        }
        if (Folder is null)
        {
            status("保存先が未設定です。先に、上の「保存先を選ぶ」で選んでください。");
            return;
        }
        var task = new CollectTask(source, Booth.Library, Name);
        downloads.Collecting.Add(task);
        try
        {
            status("買った商品を集めています…（ページの間を 5 秒あけます。進み具合は「ダウンロード」に出ます）");
            var items = await downloads.CollectBoothAsync((page, count) => Dispatcher.BeginInvoke(() => task.Report(page, count)), task.Cancellation.Token);
            task.Report(0, items.Count);
            task.Confirming = true;
            await confirmGate.WaitAsync(task.Cancellation.Token);
            try { Choose(owner, items); }
            finally { confirmGate.Release(); }
        }
        catch (OperationCanceledException)
        {
            status("買った商品を集めるのを中止しました。");
        }
        catch (Exception ex) when (ex is InvalidOperationException or TimeoutException or System.Runtime.InteropServices.COMException)
        {
            var why = ex is TimeoutException ? "ページの応答がありません" : ex.Message;
            downloads.Log($"一括 失敗 BOOTH：{ex.GetType().Name} {ex.Message}");
            status($"買った商品を集められませんでした：{why}");
            MessageBox.Show(owner, $"買った商品を集められませんでした。\n\n{why}", Caption, MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        finally
        {
            downloads.Collecting.Remove(task);
            task.Cancellation.Dispose();
        }
    }

    void Choose(Window? owner, IReadOnlyList<BoothItem> items)
    {
        if (items.Count == 0)
        {
            status("BOOTH のライブラリに、ダウンロードできる商品が見つかりませんでした。");
            return;
        }
        var states = store.GetStates(source, [.. items.Select(i => i.Id)]);
        var saved = items.Count(i => states.TryGetValue(i.Id, out var state) && state.Saved);
        var todo = items.Where(i => !(states.TryGetValue(i.Id, out var state) && state.Saved) && downloads.Find(source, i.Id) is not { IsActive: true }).ToList();
        if (todo.Count == 0)
        {
            status($"買った商品 {items.Count:N0} 件は、すべて保存済みか保存待ちです。");
            return;
        }
        var chosen = PickBooth(owner, todo, saved);
        if (chosen.Count == 0)
        {
            status("買った商品の保存を取りやめました。");
            return;
        }
        store.MarkReviewed(source, chosen.Select(i => (i.Id, (string?)Booth.ItemUrl(i.Id), (string?)i.Title)));
        var added = chosen.Count(i => downloads.Enqueue(source, i.Id, Booth.ItemUrl(i.Id), i.Title, thumbnailUrl: i.Thumb) == EnqueueResult.Added);
        status($"買った商品 {added:N0} 件の保存を予約しました。進み具合は右の「ダウンロード」の欄で確認できます。");
        PushStates([.. items.Select(i => i.Id)]);
    }
}
