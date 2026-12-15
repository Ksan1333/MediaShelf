using Xunit.Abstractions;

[assembly: TestCollectionOrderer("MediaShelf.Tests.ViewsFirst", "MediaShelf.Tests")]

namespace MediaShelf.Tests;

/// <summary>
/// 画面の部品（XAML）を作るテストの組（2026-12-15）。この組のクラスどうしは並べて動かさない（ほかのクラスとは並べて動く）。
/// WPF は、同じ XAML を 2 つのスレッドで同時に読むと中の一覧が壊れ、部品を作るところで ArgumentOutOfRangeException になることがある
/// （System.IO.Packaging.PackagePart が、読んでいるストリームの一覧をスレッドどうしで分け合うため）。
/// アプリは画面のスレッドが 1 つなので起きない。
/// </summary>
[CollectionDefinition(Name)]
public sealed class ViewCollection
{
    public const string Name = "画面の部品を作る";
}

/// <summary>1 列で動かすのでいちばん長くかかる <see cref="ViewCollection"/> を、最初に始める（あとから始めると、その分だけ全体が延びる）。</summary>
public sealed class ViewsFirst : ITestCollectionOrderer
{
    public IEnumerable<ITestCollection> OrderTestCollections(IEnumerable<ITestCollection> testCollections) =>
        testCollections.OrderBy(c => c.DisplayName == ViewCollection.Name ? 0 : 1);
}
