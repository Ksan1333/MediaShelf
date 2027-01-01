using System.Windows;
using System.Windows.Media;
using MediaShelf.Collecting;

namespace MediaShelf.App.Collect;

/// <summary>
/// 公式の地図のブロックの字を読むための見本を、この PC の字体の輪郭から作る（地図の字は、文字の情報でなく形だけで描いてあるため）。
/// C104〜C109 の地図の字に近かったのは、メイリオの太字。ほかは、回で字体が変わったときのため。
/// </summary>
static class MapLetters
{
    static readonly (string Font, bool Bold)[] Fonts = [("Meiryo", true), ("Yu Gothic UI", true), ("MS Gothic", false), ("Arial", true), ("Century Gothic", true)];

    public static IReadOnlyList<MapLetter> Read()
    {
        var letters = new List<MapLetter>();
        foreach (var (font, bold) in Fonts)
        {
            if (!new Typeface(new FontFamily(font), FontStyles.Normal, bold ? FontWeights.Bold : FontWeights.Normal, FontStretches.Normal).TryGetGlyphTypeface(out var face))
                continue;
            foreach (var letter in ComikeMapReader.Letters)
                if (face.CharacterToGlyphMap.TryGetValue(letter, out var glyph))
                    letters.Add(new(letter, [.. Rings(face.GetGlyphOutline(glyph, 100, 100))]));
        }
        return letters;
    }

    static IEnumerable<MapPoint[]> Rings(Geometry outline)
    {
        foreach (var figure in outline.GetFlattenedPathGeometry(0.5, ToleranceType.Absolute).Figures)
        {
            List<Point> points = [figure.StartPoint];
            foreach (var segment in figure.Segments)
                points.AddRange(segment switch { PolyLineSegment many => many.Points, LineSegment one => [one.Point], _ => [] });
            if (points.Count > 2)
                yield return [.. points.Select(p => new MapPoint(p.X, p.Y))];
        }
    }
}
