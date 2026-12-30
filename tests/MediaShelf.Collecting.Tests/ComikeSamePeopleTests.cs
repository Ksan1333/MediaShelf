namespace MediaShelf.Collecting.Tests;

/// <summary>同じ人の、ほかの日の場所（2026-12-30）。</summary>
public class ComikeSamePeopleTests
{
    static ComikeCircle Circle(long id, int day, string name, string author = "", string? x = null, string? pixiv = null) =>
        new(id, day, "east123", $"東ア{id:00}a", name, author, "") { X = x, Pixiv = pixiv };

    [Fact]
    public void TheSamePerson_IsFoundOnTheOtherDays()
    {
        ComikeCircle[] circles =
        [
            Circle(1, 2, "あかぎれ堂", "架空の人", x: "fic_a"), Circle(2, 3, "しもやけ堂", "架空の人", x: "FIC_A"), // 名前が違っても、X が同じ
            Circle(3, 2, "架空の本棚", "二郎"), Circle(4, 3, "架空の本棚", "二郎"), // アカウントがなくても、名前と作者が同じ
            Circle(5, 3, "架空の本棚", "三郎"), // 作者が違う
            Circle(6, 1, "作者なし"), Circle(7, 2, "作者なし"), // 名前だけでは決めない
        ];
        var people = new ComikeSamePeople(circles);
        long[] Of(int at) => [.. people.OthersOf(circles[at]).Select(c => c.Id)];
        Assert.Equal([[2], [1], [4], [3], [], [], []], Enumerable.Range(0, circles.Length).Select(Of));
        Assert.Same(circles, people.Circles);
    }

    [Fact]
    public void AnAccountOfManyCircles_IsNotAPerson()
    {
        var circles = Enumerable.Range(1, 5).Select(i => Circle(i, i % 3 + 1, $"架空サークル{i}", $"人{i}", x: "fic_group")).ToList();
        Assert.Empty(new ComikeSamePeople(circles).OthersOf(circles[0]));
        Assert.Equal(3, new ComikeSamePeople(circles[..4]).OthersOf(circles[0]).Count);
    }
}
