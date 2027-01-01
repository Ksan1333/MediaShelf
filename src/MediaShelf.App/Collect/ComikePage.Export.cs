using System.IO;
using System.Windows;
using System.Windows.Controls;
using MediaShelf.Collecting;
using Microsoft.Win32;

namespace MediaShelf.App.Collect;

/// <summary>お気に入りの印刷と書き出し（2027-01-01 ユーザー希望。docs/design/features/event-route.md の段 5）。回った・買えたの記録は変えない。</summary>
public sealed partial class ComikePage
{
    internal enum ExportKind { Print, List, Catalog }

    /// <summary>「…」の、印刷と書き出し。</summary>
    void AddExportItems(ContextMenu menu)
    {
        if (favorites.Count == 0)
            return;
        menu.Items.Add(new Separator());
        menu.Items.Add(Item("印刷用の PDF を作る…", () => Export(ExportKind.Print)));
        menu.Items.Add(Item("お気に入りを CSV に書き出す…", () => Export(ExportKind.List)));
        if (comike.IsComike)
            menu.Items.Add(Item("お気に入りを CSV に書き出す（カタログの形）…", () => Export(ExportKind.Catalog)));
    }

    void Export(ExportKind kind)
    {
        var name = string.Concat($"{comike.Title} {kind switch { ExportKind.Print => "回る順", ExportKind.List => "お気に入り", _ => "チェックリスト" }}".Split(Path.GetInvalidFileNameChars()));
        var dialog = new SaveFileDialog { FileName = name + (kind == ExportKind.Print ? ".pdf" : ".csv"), Filter = kind == ExportKind.Print ? "PDF|*.pdf" : "CSV|*.csv" };
        if (dialog.ShowDialog(Window.GetWindow(this)) == true)
            _ = ExportAsync(kind, dialog.FileName);
    }

    internal async Task ExportAsync(ExportKind kind, string path)
    {
        SaveTexts(); // 書いている途中のメモも入れる
        var (from, info) = (files, comike);
        try
        {
            if (kind == ExportKind.Catalog)
            {
                var all = favorites.Select(f => (f.Circle, f.Priority ?? ComikePriority.Want, f.Memo ?? "")).ToList();
                await Run(() => { File.WriteAllBytes(path, ComikeCatalogCsv.Write(info, all)); return true; });
                status($"{all.Count:N0} サークルを、カタログのチェックリストの形で書き出しました：{path}");
                return;
            }
            if (await HallsToPrintAsync(() => !ReferenceEquals(from, files)) is not { } halls)
                return; // 別の回へ切り替えた
            if (kind == ExportKind.Print)
            {
                if (halls.Count == 0)
                {
                    status("これから回るお気に入りがありません。");
                    return;
                }
                var venue = info.IsComike ? from.VenuePictures() : [];
                await Run(() => { ComikePrint.Save(path, info.Title, halls, venue, DateTime.Now); return true; });
                status($"回る順を、印刷用の PDF にしました：{path}");
                return;
            }
            var order = halls.SelectMany(h => h.Rows.Select(r => (r.Circle.Id, r.Number))).Select((r, i) => (r.Id, r.Number, At: i)).ToDictionary(r => r.Id);
            var names = info.Halls.ToDictionary(h => h.Key, h => info.Halls.Count > 1 ? h.Name : "");
            var rows = favorites.OrderBy(f => f.Circle.Day).ThenBy(f => order.TryGetValue(f.Circle.Id, out var at) ? at.At : int.MaxValue)
                .Select(f => new ComikeListRow(order.TryGetValue(f.Circle.Id, out var at) ? at.Number : null, names.GetValueOrDefault(f.Circle.Hall, ""), f.Circle, f.Priority ?? ComikePriority.Want, f.Memo ?? "", f.IsVisited)).ToList();
            await Run(() => { File.WriteAllBytes(path, ComikeListCsv.Write(info, rows)); return true; });
            status($"{rows.Count:N0} サークルを CSV に書き出しました：{path}");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException or ArgumentException)
        {
            status("書き出せませんでした：" + ex.Message);
        }
    }

    /// <summary>全部の日の、これから回るお気に入りを、ホールごとの回る順で（企業ブースなど、地図のないものは後ろに）。途中で要らなくなったら null。</summary>
    async Task<List<ComikePrintHall>?> HallsToPrintAsync(Func<bool> stale)
    {
        var found = new List<ComikePrintHall>();
        for (var day = 1; day <= comike.DayCount; day++)
        {
            if (await PlanDayAsync(day, mustFirst: false, stale) is not { } plans)
                return null;
            var (text, left) = (comike.DayCount > 1 ? comike.DayText(day) : comike.DateText(1) ?? "", favorites.Where(f => !f.IsVisited && f.Circle.Day == day).ToDictionary(f => f.Circle.Id));
            MapPoint? At(string key) => ComikePlan.PointOf(plan.GetValueOrDefault(key));
            ComikeHall? last = null;
            foreach (var (hall, map, route) in plans)
            {
                var rows = new List<ComikePrintRow>();
                foreach (var (leg, i) in route.Legs.Select((l, i) => (l, i)))
                    if (left.Remove(leg.Id, out var entry))
                        rows.Add(RowOf(entry, map is { HasArea: false } ? i + 1 : null));
                rows.AddRange(left.Values.Where(f => f.Circle.Hall == hall.Key).ToList().Select(f => // 地図に机のないもの
                {
                    left.Remove(f.Circle.Id);
                    return RowOf(f, null);
                }));
                var memo = last is null ? "" : plan.GetValueOrDefault(ComikePlan.Between(last.Key, hall.Key), "");
                found.Add(new(day, text, comike.Halls.Count > 1 ? hall.Name : "", map is { HasArea: false } ? map : null, route, At(ComikePlan.Start(day, hall.Key)), At(ComikePlan.Goal(day, hall.Key)),
                    memo.Length > 0 ? $"{ShortName(last!)} から：{memo}" : "", rows));
                last = hall;
            }
            foreach (var group in left.Values.GroupBy(f => f.Circle.Hall))
                found.Add(new(day, text, comike.Halls.FirstOrDefault(h => h.Key == group.Key)?.Name ?? "", null, ComikeRouted.None, null, null, "", [.. group.Select(f => RowOf(f, null))]));
        }
        return found;

        static ComikePrintRow RowOf(ComikeEntry entry, int? number) => new(number, entry.Circle, entry.Priority ?? ComikePriority.Want, entry.Memo ?? "");
    }
}
