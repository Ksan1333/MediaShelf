using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;
using MediaShelf.Core.Bundles;

namespace MediaShelf.App.ViewModels;

/// <summary>「はじめの準備」で決めたこと（data の library-setup.json）。ライブラリの DB には何も書かない。</summary>
public sealed record LibrarySetupChoices
{
    /// <summary>入れるフォルダー（null はまだ選んでいない: 登録したフォルダーから始める）。</summary>
    public IReadOnlyList<string>? Folders { get; init; }

    /// <summary>候補になくても出さないフォルダー。</summary>
    public IReadOnlyList<string> Skipped { get; init; } = [];

    /// <summary>先に印を付けた候補のうち、印を外したもの。</summary>
    public IReadOnlyList<string> Shown { get; init; } = [];

    public IReadOnlyDictionary<string, NameMeaning> Meanings { get; init; } = new Dictionary<string, NameMeaning>();

    /// <summary>種類（<see cref="KindSorter"/> の Key → 種類の Key）。</summary>
    public IReadOnlyDictionary<string, string> Kinds { get; init; } = new Dictionary<string, string>();

    /// <summary>自分で足した種類（足したときの名前。付け直した名前は <see cref="KindNames"/>）。</summary>
    public IReadOnlyList<string> AddedKinds { get; init; } = [];

    /// <summary>自分で足した種類 → 付け直した名前。</summary>
    public IReadOnlyDictionary<string, string> KindNames { get; init; } = new Dictionary<string, string>();

    /// <summary>種類の Key → さらに分ける基準（使う順）。</summary>
    public IReadOnlyDictionary<string, IReadOnlyList<SplitRule>> Splits { get; init; } = new Dictionary<string, IReadOnlyList<SplitRule>>();

    /// <summary>作品の ID → 自動で分けた結果を、自分で直したもの。</summary>
    public IReadOnlyDictionary<string, IReadOnlyDictionary<SplitBy, string>> Fixes { get; init; } = new Dictionary<string, IReadOnlyDictionary<SplitBy, string>>();

    /// <summary>全部を見る画面で、最後に選んだ種類（null は「すべて」）。</summary>
    public string? ShownKind { get; init; }

    public IReadOnlyDictionary<string, FolderChoice> Parts { get; init; } = new Dictionary<string, FolderChoice>();

    /// <summary>大きいカードを日付で分け、少ない月を年にまとめる。</summary>
    public bool EvensSizes { get; init; } = true;

    /// <summary>別々のフォルダーにある同じ人を、1 枚にまとめる。</summary>
    public bool JoinsPeople { get; init; } = true;

    /// <summary>大きいカードの Key → 選んだ分け方。</summary>
    public IReadOnlyDictionary<string, BundleSpan> Spans { get; init; } = new Dictionary<string, BundleSpan>();

    /// <summary>まとめずに、別々のままにする人。</summary>
    public IReadOnlyList<string> Apart { get; init; } = [];

    /// <summary>ここまでに登録した作品は、もう確かめた（null は、まだ「この形で見る」を押していない）。</summary>
    public DateTime? SeenUntil { get; init; }

    public LibrarySetupStep Step { get; init; } = LibrarySetupStep.Folders;

    private static readonly JsonSerializerOptions Options = new() { WriteIndented = true, Converters = { new JsonStringEnumConverter() } };

    private static readonly Lock Gate = new();

    /// <summary>ないか読めなければ、初めの形。</summary>
    public static LibrarySetupChoices Load(string? path)
    {
        try
        {
            if (path is not null && File.Exists(path))
                return JsonSerializer.Deserialize<LibrarySetupChoices>(File.ReadAllText(path), Options) ?? new();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException)
        {
        }
        return new();
    }

    public void Save(string path)
    {
        lock (Gate)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path + ".tmp", JsonSerializer.Serialize(this, Options));
            File.Move(path + ".tmp", path, overwrite: true);
        }
    }
}
