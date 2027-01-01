using System.Text;

namespace MediaShelf.Collecting.Tests;

/// <summary>公式の地図の PDF から配置図を作る（架空のホールで。本物の図では、持ち主の PC で確かめる）。</summary>
public class ComikeMapReaderTests
{
    /// <summary>島 7 つ（い〜く。右から左へ）と、壁「あ」。下の壁は 1〜12、右の壁は 13〜20、上の壁は 25〜32（21〜24 は出入口で、ない）。</summary>
    static FakeHallMap Hall(FakeHallMap.Frame frames = FakeHallMap.Frame.Lines, string names = "いうえおかきく", char wall = 'あ', Action<FakeHallMap>? first = null)
    {
        var hall = new FakeHallMap { Frames = frames };
        first?.Invoke(hall);
        hall.Ink(0.8);
        for (var i = 0; i < names.Length; i++)
            hall.Island(names[i], 560 - i * 62, i % 3 == 1 ? 90 : 107.2, i % 3 == 1 ? [11, 9, 7] : [9, 9, 6]);
        for (var i = 0; i < 12; i++) hall.Desk(1 + i, 200 + i * 11.4, 440, 11.4, 7.6);
        for (var i = 0; i < 8; i++) hall.Desk(13 + i, 640, 400 - i * 11.4, 7.6, 11.4);
        for (var i = 0; i < 8; i++) hall.Desk(25 + i, 500 - i * 11.4, 50, 11.4, 7.6);
        hall.Letter(wall, 300, 420);
        hall.Letter(wall, 620, 340);
        return hall;
    }

    static ComikeDesk At(ComikeMap map, double x, double y) => Assert.Single(map.Desks, d => d.Rect.Contains(x, y));

    /// <summary>縦の島の、上から row 行目（まとまりの切れ目は 16）。</summary>
    static string Row(ComikeMap map, double seam, double top, int row, int breaks)
    {
        var y = top + (row + 0.5) * FakeHallMap.DeskHeight + breaks * 16;
        return $"{Name(At(map, seam - 6, y))} {Name(At(map, seam + 6, y))}";
    }

    static string Name(ComikeDesk d) => d.Block + d.Number;

    [Theory]
    [InlineData(FakeHallMap.Frame.Lines)]
    [InlineData(FakeHallMap.Frame.Bars)]
    [InlineData(FakeHallMap.Frame.Boxes)]
    public void Islands_AreNumberedFromTheLowerRight_WhateverTheFramesAreDrawnWith(object frames)
    {
        var draft = Hall((FakeHallMap.Frame)frames).Read();
        var map = draft.Map;
        Assert.Equal(48 * 5 + 54 * 2 + 28, map.Desks.Count);
        Assert.True(draft.Agree > 0.85, $"合った割合 {draft.Agree}"); // 架空の字は、本物より似たものが多い
        Assert.Equal("い25 い24", Row(map, 560, 107.2, 0, 0));
        Assert.Equal("い34 い15", Row(map, 560, 107.2, 9, 1));
        Assert.Equal("い48 い1", Row(map, 560, 107.2, 23, 2));
        Assert.Equal("う28 う27", Row(map, 498, 90, 0, 0));
        Assert.Equal("く48 く1", Row(map, 188, 107.2, 23, 2));
        // a・b は番号の増える向き：右の列は上へ増えるので、b が上
        var (one, last) = (At(map, 566, 107.2 + 32 + 23.5 * FakeHallMap.DeskHeight), At(map, 554, 107.2 + 32 + 23.5 * FakeHallMap.DeskHeight));
        Assert.True(one is { Stacked: true, Reversed: true, Wall: false } && last is { Stacked: true, Reversed: false });
        Assert.True(one.Part("b").Y < one.Part("a").Y);
        Assert.Equal(FakeHallMap.DeskHeight / 1.8, map.Meter!.Value, 2);
        Assert.Equal("あいうえおかきく", string.Concat(map.Labels.Select(l => l.Text).Distinct().Order()));
        Assert.DoesNotContain(draft.Doubts, d => d.Kind == MapDoubtKind.Block);
    }

    [Fact]
    public void Walls_AreReadWithTheDigitsOfTheIslands_AndMissingNumbersStayMissing()
    {
        var draft = Hall().Read();
        var wall = draft.Map.Desks.Where(d => d.Wall).OrderBy(d => d.Number).ToList();
        Assert.All(wall, d => Assert.Equal("あ", d.Block));
        Assert.Equal([.. Enumerable.Range(1, 20), .. Enumerable.Range(25, 8)], wall.Select(d => d.Number));
        Assert.Equal("あ1", Name(At(draft.Map, 200, 440)));
        Assert.Equal("あ20", Name(At(draft.Map, 640, 400 - 7 * 11.4)));
        Assert.Equal("あ25", Name(At(draft.Map, 500, 50)));
        Assert.True(At(draft.Map, 200, 440) is { Stacked: false, Reversed: false } && At(draft.Map, 640, 400) is { Stacked: true, Reversed: true } && At(draft.Map, 500, 50) is { Stacked: false, Reversed: true });
        Assert.Empty(draft.Doubts);
    }

    [Fact]
    public void SlantedWalls_AreTurnedStraight_EvenWhenTheirDigitsLieSideways()
    {
        var hall = Hall();
        var turn = 57 * Math.PI / 180;
        for (var i = 0; i < 9; i++) // 33〜41。字は机の向きから 90 度
            hall.Desk(33 + i, 60 + i * 11.4 * Math.Cos(turn), 380 - i * 11.4 * Math.Sin(turn), 11.4, 7.6, -turn, Math.PI / 2);
        hall.Letter('あ', 60, 330);
        var draft = hall.Read();
        Assert.Equal([.. Enumerable.Range(33, 9)], draft.Map.Desks.Where(d => d.Rect.X < 150 && d.Wall && d.Rect.Y > 250).OrderByDescending(d => d.Rect.Y).Select(d => d.Number));
        Assert.Equal(28 + 9, draft.Map.Desks.Count(d => d.Wall));
    }

    [Fact]
    public void DeskUnderAPillar_IsLeftOut_ButItsNumberIsCounted()
    {
        var hall = Hall();
        var y = 107.2 + 2 * FakeHallMap.DeskHeight;
        hall.Ink(1);
        hall.Box(560 - 12.5, y - 0.5, 13, FakeHallMap.DeskHeight + 1); // い27 の上の柱
        hall.Box(600, 200, 9, 9); // 通路の柱
        hall.Ink(0, 0.4);
        hall.Box(360, 425, 60, 30); // 窓口
        hall.Ink(0);
        hall.Box(370, 435, 5, 5);
        var draft = hall.Read();
        Assert.DoesNotContain(draft.Map.Desks, d => d.Block == "い" && d.Number == 27);
        Assert.Equal("い28 い21", Row(draft.Map, 560, 107.2, 3, 0));
        Assert.Equal(2, draft.Map.Buildings.Count);
        Assert.Single(draft.Map.Structures);
    }

    /// <summary>C109 の西1・2「あ35」「め20」の形：黒い柱を先に塗り、その上に番号を黒で書いてある（紙の上では見えない）。</summary>
    [Fact]
    public void DeskOnABlackBox_IsLeftOut_EvenWhenItsNumberIsDrawnLater()
    {
        var draft = Hall(first: hall =>
        {
            hall.Ink(1);
            hall.Box(500 - 3 * 11.4 - 5.7, 50 - 3.8, 11.4, 7.6); // 上の壁の あ28
            hall.Box(200 + 4 * 11.4 - 6.2, 440 - 4.3, 12.4, 8.6); // 下の壁の あ5 は、黒の上に白を重ねてあるので、机
            hall.Ink(0);
            hall.Box(200 + 4 * 11.4 - 5.7, 440 - 3.8, 11.4, 7.6);
        }).Read();
        Assert.Equal([.. Enumerable.Range(1, 20), 25, 26, 27, 29, 30, 31, 32], draft.Map.Desks.Where(d => d.Wall).Select(d => d.Number).Order());
        Assert.Equal("あ29", Name(At(draft.Map, 500 - 4 * 11.4, 50)));
        Assert.Empty(draft.Doubts);
    }

    /// <summary>C109 の南1・2「a20」の形：右の壁に 1 台だけ離れていて、次の番号は上の壁にある。向きは、同じ壁の前の番号にそろえる。</summary>
    [Fact]
    public void LoneDeskNextToACorner_FollowsItsOwnWall()
    {
        var hall = Hall();
        hall.Desk(21, 640, 185, 7.6, 11.4);
        var lone = At(hall.Read().Map, 640, 185);
        Assert.Equal(("あ21", true, true), (Name(lone), lone.Stacked, lone.Reversed));
    }

    [Fact]
    public void Blocks_AreNamedByTheirOrder_EvenWhenTheOneNextToTheWallIsClosed()
    {
        // 「今回「い」ブロックはありません」の回。う〜け の 7 つと、壁は「あ」
        var draft = Hall(names: "うえおかきくけ").Read();
        Assert.Equal("う25 う24", Row(draft.Map, 560, 107.2, 0, 0));
        Assert.Equal("け48 け1", Row(draft.Map, 188, 107.2, 23, 2));
        Assert.All(draft.Map.Desks.Where(d => d.Wall), d => Assert.Equal("あ", d.Block));
        // 大文字と小文字・パ行のある並び
        Assert.Equal(["c", "d", "e", "f", "g", "h", "i"], Hall(names: "cdefghi", wall: 'b').Read().Map.Desks.Where(d => !d.Wall).Select(d => d.Block).Distinct().Order());
        Assert.Contains(Hall(names: "ネノハパヒピフ", wall: 'ヌ').Read().Map.Desks, d => d.Block == "パ");
    }

    /// <summary>C107 の東7「N」の形：1 つのブロックが 3 つの島に分かれ、番号が続く。字は、はじめの島の下だけにある。</summary>
    [Fact]
    public void BlockSplitIntoSeveralIslands_IsReadAsOne()
    {
        var hall = Hall(names: "いうえおか");
        hall.Island('き', 250, 107.2, 6);
        hall.IslandRest(12, 188, 107.2, 9, 3);
        hall.IslandRest(36, 126, 107.2, 12);
        var draft = hall.Read();
        Assert.Equal([.. Enumerable.Range(1, 60)], draft.Map.Desks.Where(d => d.Block == "き").Select(d => d.Number).Order());
        Assert.Equal("き7 き6", Row(draft.Map, 250, 107.2, 0, 0));
        Assert.Equal("き25 き24", Row(draft.Map, 188, 107.2, 0, 0));
        Assert.Equal("き36 き13", Row(draft.Map, 188, 107.2, 11, 1));
        Assert.Equal("き49 き48", Row(draft.Map, 126, 107.2, 0, 0));
        Assert.Equal("あいうえおかき", string.Concat(draft.Map.Desks.Select(d => d.Block).Distinct().Order()));
        Assert.Empty(draft.Doubts);
    }

    /// <summary>C107 の東7 の形：隣のホール（東8）の壁の字が、次の字で、こちらの壁の近くにある。隣のホールは島が横に並んでいて読めない。</summary>
    [Fact]
    public void LetterOfTheNextHall_DoesNotTakeTheWallDesks()
    {
        var hall = Hall();
        hall.Letter('け', 670, 440); // あ13 には、「あ」の字より近い
        for (var i = 0; i < 14; i++)
        {
            hall.Desk(14 - i, 500 + i * 11.4, 470, 11.4, 7.6);
            hall.Desk(15 + i, 500 + i * 11.4, 477.6, 11.4, 7.6);
        }
        var walls = hall.Read().Map.Desks.Where(d => d.Wall).ToList();
        Assert.All(walls, d => Assert.Equal("あ", d.Block));
        Assert.Equal([.. Enumerable.Range(1, 20), .. Enumerable.Range(25, 8)], walls.Select(d => d.Number).Order());
    }

    [Fact]
    public void WallWithoutItsLetter_IsAskedAbout()
    {
        var draft = Hall(wall: '〓').Read(); // 見本にない印
        Assert.Contains(draft.Doubts, d => d is { Kind: MapDoubtKind.Block, Block: "", Count: 28 });
        Assert.Equal(28, draft.Map.Desks.Count(d => d is { Wall: true, Block: "" }));
    }

    [Fact]
    public void Map_IsSavedInTheSameShape_AndReadBack()
    {
        var hall = Hall();
        hall.Ink(1);
        hall.Box(600, 200, 9, 9);
        var map = hall.Read().Map;
        var back = ComikeMap.Parse(map.ToJson());
        Assert.Equal(map.Desks.Select(d => (d.Block, d.Number, d.Stacked, d.Reversed, d.Wall)), back.Desks.Select(d => (d.Block, d.Number, d.Stacked, d.Reversed, d.Wall)));
        Assert.Equal(map.Desks[0].Rect.X, back.Desks[0].Rect.X, 1);
        Assert.Equal((map.Meter!.Value, map.Buildings.Count, map.Labels.Count), (back.Meter!.Value, back.Buildings.Count, back.Labels.Count), new Close());
        Assert.Null(ComikeMap.Parse("""{"vb":[0,0,10,10],"S":2,"c":[]}""").Meter); // 前からある配置図
    }

    sealed class Close : IEqualityComparer<(double Meter, int, int)>
    {
        public bool Equals((double Meter, int, int) x, (double Meter, int, int) y) => Math.Abs(x.Meter - y.Meter) < 0.001 && x.Item2 == y.Item2 && x.Item3 == y.Item3;
        public int GetHashCode((double Meter, int, int) x) => 0;
    }

    [Fact]
    public void Pdf_OfTheNewerKind_IsReadToo_AndOthersAreRefused()
    {
        var hall = Hall();
        Assert.Equal(PdfDrawing.Read(hall.ToPdf()).Shapes.Count, PdfDrawing.Read(hall.ToPdf(packed: true)).Shapes.Count);
        Assert.Throws<FormatException>(() => PdfDrawing.Read(Encoding.ASCII.GetBytes("<html>見つかりません</html>")));
        Assert.Throws<FormatException>(() => PdfDrawing.Read(Encoding.ASCII.GetBytes("%PDF-1.4\n1 0 obj\n<</Type/Catalog>>\nendobj")));
        var cut = hall.ToPdf();
        Assert.Throws<FormatException>(() => PdfDrawing.Read(cut[..(cut.Length / 2)]));
        // 机のない図
        var empty = new FakeHallMap();
        empty.Ink(1);
        empty.Box(10, 10, 100, 100);
        Assert.Throws<FormatException>(() => empty.Read());
    }

    [Fact]
    public void Pdf_Drawing_FollowsTheMatrixAndCurves()
    {
        const string Code = "q 2 0 0 2 10 20 cm 0 0 0 1 k 5 5 10 10 re f Q 1 1 1 rg 0 0 m 0 10 10 10 10 0 c h f .5 .5 .5 RG 3 w 1 1 m 9-5 l S (\\)\\( BT) Tj BI /W 1 ID \0\0Q EI 0 g 0 0 m 1 0 l 1 1 l n";
        var shapes = new PdfPainter(0, 100).Draw(Encoding.Latin1.GetBytes(Code));
        Assert.Equal(3, shapes.Count);
        Assert.Equal((20, 50, 20, 20, true, false), (shapes[0].X, shapes[0].Y, shapes[0].Width, shapes[0].Height, shapes[0].Dark, shapes[0].Curved));
        Assert.True(shapes[1] is { White: true, Curved: true, Stroked: false } && shapes[1].Height > 6);
        Assert.Equal((3.0, 8.0, 6.0, true, false), (shapes[2].Line, shapes[2].Width, shapes[2].Height, shapes[2].Stroked, shapes[2].Dark));
    }
}
