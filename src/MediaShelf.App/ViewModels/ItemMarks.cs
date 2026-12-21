namespace MediaShelf.App.ViewModels;

/// <summary>カードの文字起こしの印。</summary>
public enum SpeechMark
{
    None,

    /// <summary>文字に起こしてある（フォルダーの作品は、中の 1 本でも）。</summary>
    Done,

    /// <summary>起こしている・順番を待っている。</summary>
    Working,
}

/// <summary>
/// カードの印の元（2026-12-21 ユーザー希望「切り取った時、サムネが半透明になってほしい」「既にされてるやつがどれか分からない」）。
/// どれもフルパスのキー（CatalogStore.PathKey）。作ったら変えない（行を裏で作るスレッドからも読む）。
/// </summary>
internal sealed class ItemMarks
{
    public static readonly ItemMarks None = new([], [], []);

    private readonly HashSet<string> _cut, _spoken, _working, _spokenFolders, _workingFolders;

    public ItemMarks(IEnumerable<string> cut, IEnumerable<string> spoken, IEnumerable<string> working)
    {
        _cut = new(cut, StringComparer.Ordinal);
        _spoken = new(spoken, StringComparer.Ordinal);
        _working = new(working, StringComparer.Ordinal);
        _spokenFolders = Folders(_spoken);
        _workingFolders = Folders(_working);
    }

    public IReadOnlySet<string> Cut => _cut;
    public IReadOnlySet<string> Spoken => _spoken;
    public IReadOnlySet<string> Working => _working;

    public bool HasCut => _cut.Count > 0;
    public bool HasSpeech => _spoken.Count > 0 || _working.Count > 0;

    public bool IsCut(string? key) => key is not null && _cut.Contains(key);

    /// <summary>folder はフォルダー・束ねた作品（中のファイルのどれかで決める）。</summary>
    public SpeechMark SpeechOf(string? key, bool folder) =>
        key is null ? SpeechMark.None
        : _working.Contains(key) || (folder && _workingFolders.Contains(key)) ? SpeechMark.Working
        : _spoken.Contains(key) || (folder && _spokenFolders.Contains(key)) ? SpeechMark.Done
        : SpeechMark.None;

    public ItemMarks WithCut(IEnumerable<string> cut) => new(cut, _spoken, _working);

    public ItemMarks WithSpeech(IEnumerable<string> spoken, IEnumerable<string> working) => new(_cut, spoken, working);

    /// <summary>ファイルの入っているフォルダー（上のフォルダーも全部）。</summary>
    private static HashSet<string> Folders(HashSet<string> files)
    {
        var folders = new HashSet<string>(StringComparer.Ordinal);
        foreach (var file in files)
        {
            for (var end = file.LastIndexOf('\\'); end > 0; end = file.LastIndexOf('\\', end - 1))
            {
                if (!folders.Add(file[..end]))
                    break; // ここから上は、もう足してある
            }
        }
        return folders;
    }
}
