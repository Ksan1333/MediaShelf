using System.Globalization;

namespace MediaShelf.Collecting;

/// <summary>会場の地図の絵 1 枚。</summary>
/// <param name="Number">絵の番号（ファイルの名前。消した絵の番号は、ほかの絵に使わない）。</param>
/// <param name="Url">元の投稿（自分で選んだ画像なら null）。</param>
/// <param name="At">投稿した日時。投稿から入れた絵でなければ、入れた日時。</param>
public sealed record ComikeVenuePicture(string Path, int Number, string? Url, DateTimeOffset At);

/// <summary>
/// 会場の地図の絵（ホールの間の通り方・入場の列・トイレなど。2027-01-01 ユーザー希望。venue\番号.jpg）。
/// 通り方は回・日・時間で変わるので、道順はアプリに入れず、その回に出た絵を自分で入れる。元の投稿は、お品書きと同じ pictures.json に書く。
/// </summary>
public sealed partial class ComikeFiles
{
    string VenueFolder => Path.Combine(Folder, "venue");

    /// <summary>入れた順。</summary>
    public IReadOnlyList<ComikeVenuePicture> VenuePictures()
    {
        if (!Directory.Exists(VenueFolder))
            return [];
        var sources = ReadSources();
        return [.. Directory.EnumerateFiles(VenueFolder, "*.jpg").Select(p => (Path: p, Number: NumberOf(p))).Where(p => p.Number > 0).OrderBy(p => p.Number).Select(p =>
        {
            var url = sources.GetValueOrDefault(KeyOf(p.Path)) is { Length: > 0 } source ? source : null;
            return new ComikeVenuePicture(p.Path, p.Number, url, PostLink.Find(url) is [{ PostedAt: { } at }, ..] ? at : File.GetLastWriteTime(p.Path));
        })];
    }

    public string? VenuePicture(int number) => VenuePath(number) is var path && File.Exists(path) ? path : null;

    /// <summary>次に入れる絵の場所。</summary>
    public string NextVenuePath()
    {
        var start = KeyOf(Path.Combine(VenueFolder, "x"))[..^1];
        var used = (Directory.Exists(VenueFolder) ? Directory.EnumerateFiles(VenueFolder, "*.jpg") : []).Concat(ReadSources().Keys.Where(k => k.StartsWith(start, StringComparison.Ordinal)));
        return VenuePath(used.Select(NumberOf).DefaultIfEmpty(0).Max() + 1);
    }

    string VenuePath(int number) => Path.Combine(VenueFolder, number.ToString(CultureInfo.InvariantCulture) + ".jpg");
}
