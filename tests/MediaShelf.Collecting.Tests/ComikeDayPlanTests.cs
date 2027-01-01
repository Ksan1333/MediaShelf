namespace MediaShelf.Collecting.Tests;

/// <summary>1 日分の回る順（ホールごとの順を、ホールの順につなぐ）。</summary>
public class ComikeDayPlanTests
{
    static readonly ComikeHall East123 = Hall("east123"), East456 = Hall("east456"), West12 = Hall("west12"), South12 = Hall("south12");

    static ComikeHall Hall(string key) => Comike.AllHalls.First(h => h.Key == key);

    static string Keys(IEnumerable<ComikeHall> halls) => string.Join(' ', halls.Select(h => h.Key));

    static IReadOnlyList<ComikeLeg> Legs(params long[] ids) => [.. ids.Select((id, i) => new ComikeLeg(id, [], i == 0 ? null : 10))];

    static string Show(IReadOnlyList<ComikeDayHall> day) => string.Join(" / ", day.Select(d => $"{d.Hall.Key}{(d.Second ? "(2)" : "")}:{string.Join(',', d.Legs.Select(l => l.Id))}"));

    [Fact]
    public void Halls_StartWhereYouEnter_ThenTheSameBuilding()
    {
        ComikeHall[] halls = [East123, East456, West12, South12];
        Assert.Equal("east123 east456 west12 south12", Keys(ComikeDayPlan.HallsInOrder(halls, null, _ => false)));
        Assert.Equal("east456 east123 west12 south12", Keys(ComikeDayPlan.HallsInOrder(halls, null, h => h == East456)));
        Assert.Equal("west12 east123 east456 south12", Keys(ComikeDayPlan.HallsInOrder(halls, "", h => h == West12)));
    }

    [Fact]
    public void Halls_FollowYourOwnOrder_AndHallsAddedLaterComeAfter()
    {
        ComikeHall[] halls = [East123, East456, West12, South12];
        Assert.Equal("south12 east456 east123 west12", Keys(ComikeDayPlan.HallsInOrder(halls, "south12 east456", _ => false)));
        Assert.Equal("west12 east123 east456 south12", Keys(ComikeDayPlan.HallsInOrder(halls, "west34 west12", _ => false))); // 西3・4 には、お気に入りがなくなった
    }

    [Fact]
    public void Halls_MoveByOne_AndStopAtTheEnds()
    {
        ComikeHall[] order = [East123, West12, South12];
        Assert.Equal("west12 east123 south12", ComikeDayPlan.Moved(order, "west12", -1));
        Assert.Equal("east123 south12 west12", ComikeDayPlan.Moved(order, "west12", 1));
        Assert.Null(ComikeDayPlan.Moved(order, "east123", -1));
        Assert.Null(ComikeDayPlan.Moved(order, "south12", 1));
        Assert.Null(ComikeDayPlan.Moved(order, "east7", 1));
    }

    [Fact]
    public void Day_JoinsTheHalls_AndMayGoAroundTwice()
    {
        (ComikeHall, IReadOnlyList<ComikeLeg>)[] halls = [(East123, Legs(1, 2, 3)), (West12, Legs()), (South12, Legs(4, 5))];
        var once = ComikeDayPlan.Join(halls, id => id is 1 or 4, twice: false);
        Assert.Equal("east123:1,2,3 / south12:4,5", Show(once));
        Assert.Equal((20, 1), (once[0].Meters, ComikeDayPlan.Changes(once)));
        // 2 周目は逆の順。折り返すホールは続けて回るので、移る回数に入らない
        var twice = ComikeDayPlan.Join(halls, id => id is 1 or 4, twice: true);
        Assert.Equal("east123:1 / south12:4 / south12(2):5 / east123(2):2,3", Show(twice));
        Assert.Equal(2, ComikeDayPlan.Changes(twice));
        Assert.Empty(ComikeDayPlan.Join([(West12, Legs())], _ => true, twice: true));
    }
}
