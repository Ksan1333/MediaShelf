using System.Buffers.Binary;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace MediaShelf.Collecting.Tests;

/// <summary>架空の作品だけの hitomi.la：題名の索引（2 段の木）と作品の記録。本物と同じ形で返し、聞かれた所を残す。</summary>
sealed class FakeHitomiSite
{
    readonly List<(int Id, string Title, string Language, string[] Artists, string[] Parodies)> works = [];
    byte[] index = [], data = [];

    public List<(string Url, (long From, long To)? Range)> Asked { get; } = [];

    /// <summary>番号 → ページ数（なければ 0）。</summary>
    public Dictionary<int, int> PageCounts { get; } = [];

    /// <summary>これを返すと、どこを聞かれてもその番号で断る。</summary>
    public HttpStatusCode? Refusal { get; set; }

    public void Add(int id, string title, string language, string[] artists, params string[] parodies) => works.Add((id, title, language, artists, parodies));

    /// <summary>空白で区切った言葉と、その中の 3〜4 文字を引けるようにする。</summary>
    static IEnumerable<string> WordsOf(string title) => title.ToLowerInvariant().Split(' ', StringSplitOptions.RemoveEmptyEntries)
        .SelectMany(w => new[] { 3, 4 }.SelectMany(n => Enumerable.Range(0, Math.Max(0, w.Length - n + 1)).Select(i => w.Substring(i, n))).Append(w)).Distinct();

    void Build()
    {
        var found = works.SelectMany(w => WordsOf(w.Title).Select(word => (Key: SHA256.HashData(Encoding.UTF8.GetBytes(word))[..4], w.Id)))
            .GroupBy(w => Convert.ToHexString(w.Key)).OrderBy(g => g.Key, StringComparer.Ordinal).ToList();
        var (ids, entries) = (new MemoryStream(), new List<(byte[] Key, long At, int Length)>());
        foreach (var group in found)
        {
            var list = group.Select(g => g.Id).Distinct().ToList();
            entries.Add((group.First().Key, ids.Length, 4 + list.Count * 4));
            foreach (var n in list.Prepend(list.Count))
                ids.Write(Int(n));
        }
        data = ids.ToArray();
        // 根に 16 個まで、その間に 16 個ずつ
        var step = Math.Max(1, (int)Math.Ceiling((entries.Count - 16) / 17.0) + 1);
        var (root, children) = (new List<(byte[], long, int)>(), new List<List<(byte[], long, int)>> { new() });
        foreach (var entry in entries)
            if (children[^1].Count == step - 1 && root.Count < 16)
            {
                root.Add(entry);
                children.Add([]);
            }
            else
                children[^1].Add(entry);
        if (children.Exists(c => c.Count > 16))
            throw new InvalidOperationException("架空の作品が多すぎます。");
        index = [.. Node(root, [.. children.Select((_, i) => 464L * (i + 1))]), .. children.SelectMany(c => Node(c, []))];

        static byte[] Node(List<(byte[] Key, long At, int Length)> items, long[] to)
        {
            var node = new MemoryStream();
            node.Write(Int(items.Count));
            foreach (var item in items)
            {
                node.Write(Int(item.Key.Length));
                node.Write(item.Key);
            }
            node.Write(Int(items.Count));
            foreach (var (_, at, length) in items)
            {
                node.Write(Long(at));
                node.Write(Int(length));
            }
            for (var i = 0; i < 17; i++)
                node.Write(Long(to.ElementAtOrDefault(i)));
            node.SetLength(464);
            return node.ToArray();
        }
    }

    static byte[] Int(int v)
    {
        var bytes = new byte[4];
        BinaryPrimitives.WriteInt32BigEndian(bytes, v);
        return bytes;
    }

    static byte[] Long(long v)
    {
        var bytes = new byte[8];
        BinaryPrimitives.WriteInt64BigEndian(bytes, v);
        return bytes;
    }

    public Task<byte[]> ReadAsync(string url, (long From, long To)? range, CancellationToken ct)
    {
        if (index.Length == 0)
            Build();
        Asked.Add((url, range));
        if (Refusal is { } refusal)
            throw new HttpRequestException("断る", null, refusal);
        byte[] Part(byte[] from) => range is { } r ? from[(int)r.From..(int)Math.Min(from.Length, r.To + 1)] : throw new InvalidOperationException("索引を丸ごと取ろうとしました。");
        return Task.FromResult(url[HitomiIndex.Origin.Length..] switch
        {
            "/galleriesindex/version" => "1700000000\n"u8.ToArray(),
            "/galleriesindex/galleries.1700000000.index" => Part(index),
            "/galleriesindex/galleries.1700000000.data" => Part(data),
            var path when works.Find(w => path == $"/galleries/{w.Id}.js") is { Id: > 0 } work => Encoding.UTF8.GetBytes("var galleryinfo = " + JsonSerializer.Serialize(new
            {
                files = Enumerable.Repeat(new { hash = new string('a', 64), width = 400, height = 560 }, PageCounts.GetValueOrDefault(work.Id)), japanese_title = work.Title, title = "romaji", language = work.Language,
                artists = work.Artists.Select(a => new { artist = a, url = $"/artist/{Uri.EscapeDataString(a)}-all.html" }), parodys = work.Parodies.Select(p => new { parody = p }), tags = new[] { new { tag = "glasses" } }, date = "2026-12-30 12:00:00+09",
            })),
            _ => throw new HttpRequestException("ない", null, HttpStatusCode.NotFound),
        });
    }

    /// <summary>ブラウザーの代わりに読む所（HttpClient）から使う。</summary>
    public HttpMessageHandler Handler => new SiteHandler(this);

    sealed class SiteHandler(FakeHitomiSite site) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var range = request.Headers.Range?.Ranges.Single();
            try
            {
                var read = await site.ReadAsync(request.RequestUri!.AbsoluteUri, range is null ? null : (range.From!.Value, range.To!.Value), cancellationToken);
                return new(range is null ? HttpStatusCode.OK : HttpStatusCode.PartialContent) { Content = new ByteArrayContent(read) };
            }
            catch (HttpRequestException ex) when (ex.StatusCode is { } status)
            {
                return new(status);
            }
        }
    }

    public async Task<HitomiGallery?> GalleryAsync(int id, CancellationToken ct) => HitomiPages.ParseGallery(Encoding.UTF8.GetString(await ReadAsync(HitomiPages.GalleryUrl($"{id}", null), null, ct)));
}
