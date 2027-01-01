using System.Text.Json;
using System.Text.Json.Serialization;

namespace MediaShelf.Collecting;

/// <summary>調べて分かったことを、鍵ごとに 1 つずつ覚えておく JSON のファイル（{"名前": [ … ]}）。</summary>
public abstract class InfoStore<T> where T : class
{
    private static readonly JsonSerializerOptions Json = new()
    {
        WriteIndented = true, DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull, Converters = { new JsonStringEnumConverter() },
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    private readonly string _path, _list;
    private readonly Func<T, string?> _keyOf;
    private readonly Func<T, T> _fix;
    private readonly Lock _gate = new();
    private readonly Dictionary<string, T> _all = [];
    private bool _loaded, _isWaiting;

    /// <param name="list">並びの名前。</param>
    /// <param name="keyOf">1 つの鍵（壊れていて読めないものは null）。</param>
    /// <param name="fix">古いファイルに、なかった値を足す。</param>
    protected InfoStore(string path, string list, Func<T, string?> keyOf, Func<T, T>? fix = null)
    {
        (_path, _list, _keyOf, _fix) = (path, list, keyOf, fix ?? (i => i));
        Load();
    }

    /// <summary>ファイルから読む。ほかのプログラムがつかんでいて読めなければ、次に覚えるときにもう一度読む（読めないまま書くと、前の記録が消える）。</summary>
    private void Load()
    {
        if (_loaded || Read() is not { } read)
            return;
        _loaded = true;
        foreach (var (key, info) in read)
            _all.TryAdd(key, info);
    }

    private Dictionary<string, T>? Read()
    {
        if (!KeptText.TryRead(_path, out var text))
            return null;
        try
        {
            if (text is not null && JsonSerializer.Deserialize<Dictionary<string, List<T>>>(text, Json)?.GetValueOrDefault(_list) is { } list)
                return list.Where(i => _keyOf(i) is not null).GroupBy(i => _keyOf(i)!).ToDictionary(g => g.Key, g => _fix(g.Last()));
        }
        catch (JsonException)
        {
            KeptText.KeepBroken(_path); // 壊れている。控えを残して、はじめから調べ直す
        }
        return [];
    }

    public T? Get(string key)
    {
        lock (_gate) return _all.GetValueOrDefault(key);
    }

    public IReadOnlyList<T> All()
    {
        lock (_gate) return [.. _all.Values];
    }

    public bool IsEmpty
    {
        get { lock (_gate) return _all.Count == 0; }
    }

    /// <summary>ためてある分を、ファイルに書く。</summary>
    public void Flush()
    {
        lock (_gate)
        {
            Load();
            if (_isWaiting)
                Write();
        }
    }

    /// <summary>覚えて、ファイルに書く。</summary>
    /// <param name="later">ファイルには <see cref="Flush"/> まで書かない（何千件も続けて覚えるとき、1 件ごとに全部を書き直さない）。</param>
    public void Put(T info, bool later = false)
    {
        lock (_gate)
        {
            Load();
            _all[_keyOf(info)!] = info;
            _isWaiting = true;
            if (!later)
                Write();
        }
    }

    private void Write()
    {
        if (!_loaded)
            return; // まだ読めない。手元にだけ覚えておき、読めたときに合わせて書く
        _isWaiting = !KeptText.TryWrite(_path, JsonSerializer.Serialize(new Dictionary<string, List<T>> { [_list] = [.. _all.OrderBy(i => i.Key, StringComparer.Ordinal).Select(i => i.Value)] }, Json));
    }
}
