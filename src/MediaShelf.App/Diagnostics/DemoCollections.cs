using System.IO;
using MediaShelf.App.Services;
using MediaShelf.Core.Catalog;
using MediaShelf.Core.Model;

namespace MediaShelf.App.Diagnostics;

/// <summary>コレクションの見本（名前はすべて架空）。</summary>
internal static class DemoCollections
{
    public const string Pin = "1234";

    public static void Prepare(LibraryService library, string data)
    {
        var works = library.ListWorks();
        var trip = library.CreateCollection("架空の海辺の旅");
        library.AddToCollection(trip, [.. works.Where(w => w.Kind is MediaKind.Image or MediaKind.Video).Take(9).Select(w => w.Id)]);
        var plan = Path.Combine(data, "架空の旅程.txt");
        File.WriteAllText(plan, "架空の旅程");
        library.AddFilesToCollection(trip, [plan, Path.Combine(data, "架空の切符.pdf")]);
        var first = library.ListCollectionItems(trip).First(i => i.WorkId is not null);
        library.SetCollectionNote(first.Id, "1 日目の朝");
        library.UpdateCollection(library.ListCollections().Single(c => c.Id == trip) with { Description = "写真と動画、旅程をひとまとめにしたもの。" });
        var read = library.CreateCollection("あとで読みたいもの");
        library.AddToCollection(read, [.. works.Where(w => w.Kind == MediaKind.Manga).Select(w => w.Id)]);
        library.SetTagsForWorks([.. works.Where(w => w.Kind == MediaKind.Video)], ["星空"], []);
        library.CreateCollection("星空の作品", new CollectionRule(["星空"], [], []));
        var locked = library.CreateCollection("架空の書類");
        library.AddToCollection(locked, [works.Last().Id]);
        library.LockCollection(locked, Pin);
        library.CloseLocks();
    }
}
