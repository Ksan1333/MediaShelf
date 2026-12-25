using Microsoft.Data.Sqlite;

namespace MediaShelf.Data;

/// <summary>作品を一度読んで分かったこと 1 つ（ページ数・白黒か・AI が見た年齢区分など）。</summary>
/// <param name="Work">作品の ID を縮めた数。</param>
/// <param name="What">何を読んだか（読み方を変えたら番号を変えると、読み直しになる）。</param>
/// <param name="Stamp">読んだときの大きさと更新日時（変わったら読み直す）。</param>
public sealed record SavedTrait(long Work, int What, long Stamp, string Value);

public sealed partial class IndexStore
{
    private const string TraitTables = """
        CREATE TABLE IF NOT EXISTS traits (
            work INTEGER NOT NULL, what INTEGER NOT NULL, stamp INTEGER NOT NULL, value TEXT NOT NULL, PRIMARY KEY (work, what)) WITHOUT ROWID;
        """;

    public IReadOnlyList<SavedTrait> GetTraits()
    {
        using var connection = Open();
        using var command = Command(connection, null, "SELECT work, what, stamp, value FROM traits;");
        using var reader = command.ExecuteReader();
        var (found, words) = (new List<SavedTrait>(), new Dictionary<string, string>(StringComparer.Ordinal));
        while (reader.Read())
        {
            var value = reader.GetString(3);
            // 同じ言葉（「R18」など）が何万も並ぶので、1 つを使い回す
            if (!words.TryGetValue(value, out var one))
                words[value] = one = value;
            found.Add(new(reader.GetInt64(0), reader.GetInt32(1), reader.GetInt64(2), one));
        }
        return found;
    }

    public void SaveTraits(IReadOnlyCollection<SavedTrait> traits)
    {
        if (traits.Count == 0)
            return;
        using var connection = Open();
        using var transaction = connection.BeginTransaction();
        using var command = Command(connection, transaction, "INSERT OR REPLACE INTO traits VALUES ($work, $what, $stamp, $value);");
        var (work, what, stamp, value) = (command.Parameters.Add("$work", SqliteType.Integer), command.Parameters.Add("$what", SqliteType.Integer),
            command.Parameters.Add("$stamp", SqliteType.Integer), command.Parameters.Add("$value", SqliteType.Text));
        foreach (var trait in traits)
        {
            (work.Value, what.Value, stamp.Value, value.Value) = (trait.Work, trait.What, trait.Stamp, trait.Value);
            command.ExecuteNonQuery();
        }
        transaction.Commit();
    }

    /// <summary>覚えている画像のベクトルを 1 つずつ見る（each に渡す配列は使い回すので、残さない）。</summary>
    public void VisitClipVectors(string model, Action<string, long, float[]> each)
    {
        using var connection = Open();
        using var command = Command(connection, null, "SELECT path_key, size, vector FROM clip_vectors WHERE model = $model AND vector IS NOT NULL;", ("$model", model));
        using var reader = command.ExecuteReader();
        float[] vector = [];
        while (reader.Read())
        {
            var packed = (byte[])reader[2];
            if (packed.Length <= 4)
                continue;
            if (vector.Length != packed.Length - 4)
                vector = new float[packed.Length - 4];
            var scale = BitConverter.ToSingle(packed, 0);
            for (var i = 0; i < vector.Length; i++)
                vector[i] = (sbyte)packed[i + 4] * scale;
            each(reader.GetString(0), reader.GetInt64(1), vector);
        }
    }
}
