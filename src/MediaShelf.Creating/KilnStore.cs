using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;

namespace MediaShelf.Creating;

public enum KilnDbState
{
    /// <summary>まだない（生成エンジンが初めて動くときに作る）。</summary>
    Missing,
    Ready,
    /// <summary>前の形（生成エンジンの migrate で新しくする）。</summary>
    Old,
    /// <summary>この MediaShelf が知らない新しい形（書き込まない。MediaShelf の更新を案内する）。</summary>
    Newer,
}

/// <summary>設定の JSON を読めない。書き込むと元の設定が消えるので、止めて知らせる。</summary>
public sealed class KilnSettingsBrokenException(Exception inner) : Exception("作る（Kiln）の設定を読めません。バックアップから戻してください", inner);

/// <summary>
/// 生成の記録（kiln.db）の、C# が読み書きする部分。表は作らない・形を変えない（それは生成エンジンだけが行う）。
/// 予約（queue）と生成の記録を足すのも生成エンジン。ここでは、判定・★・保存したプロンプトなどだけを書く。
/// </summary>
public sealed class KilnStore
{
    readonly string connectionString;
    readonly string dataDir;

    /// <param name="dataDir">kiln.db のあるフォルダー（<see cref="CreateFolder"/>）。</param>
    public KilnStore(string dataDir)
    {
        this.dataDir = dataDir;
        DbPath = Path.Combine(dataDir, "kiln.db");
        connectionString = new SqliteConnectionStringBuilder { DataSource = DbPath, Mode = SqliteOpenMode.ReadWrite, DefaultTimeout = 5 }.ToString();
    }

    public string DbPath { get; }
    public string DataDir => dataDir;

    public KilnDbState State()
    {
        if (!File.Exists(DbPath)) return KilnDbState.Missing;
        var v = One<long>("PRAGMA user_version");
        return v == EngineProtocol.Schema ? KilnDbState.Ready : v < EngineProtocol.Schema ? KilnDbState.Old : KilnDbState.Newer;
    }

    // ---- 読み書きの土台 ----

    SqliteConnection Open()
    {
        var c = new SqliteConnection(connectionString);
        c.Open();
        return c;
    }

    static SqliteCommand Cmd(SqliteConnection c, string sql, object?[] args)
    {
        var cmd = c.CreateCommand();
        cmd.CommandText = sql;
        for (var i = 0; i < args.Length; i++) cmd.Parameters.AddWithValue("@" + (i + 1).ToString(CultureInfo.InvariantCulture), args[i] ?? DBNull.Value);
        return cmd;
    }

    List<T> Many<T>(string sql, Func<Row, T> map, params object?[] args)
    {
        using var c = Open();
        using var cmd = Cmd(c, sql, args);
        using var r = cmd.ExecuteReader();
        var list = new List<T>();
        while (r.Read()) list.Add(map(new Row(r)));
        return list;
    }

    T? One<T>(string sql, params object?[] args)
    {
        using var c = Open();
        using var cmd = Cmd(c, sql, args);
        return cmd.ExecuteScalar() is { } v and not DBNull ? (T)Convert.ChangeType(v, typeof(T), CultureInfo.InvariantCulture) : default;
    }

    int Exec(string sql, params object?[] args)
    {
        using var c = Open();
        using var cmd = Cmd(c, sql, args);
        return cmd.ExecuteNonQuery();
    }

    /// <summary>書く前提のまとまり（BEGIN IMMEDIATE。この中でファイル・通信を扱わない）。</summary>
    T Write<T>(Func<SqliteConnection, T> body)
    {
        using var c = Open();
        using var t = c.BeginTransaction(deferred: false);
        var r = body(c);
        t.Commit();
        return r;
    }

    /// <summary>列を 0 番から順に読む。</summary>
    sealed class Row(SqliteDataReader r)
    {
        int i;
        public string Str() => StrN() ?? "";
        public string? StrN() => r.IsDBNull(i) ? Skip<string?>() : r.GetString(i++);
        public int Int() => (int)Long();
        public int? IntN() => (int?)LongN();
        public long Long() => LongN() ?? 0;
        public long? LongN() => r.IsDBNull(i) ? Skip<long?>() : r.GetInt64(i++);
        public double? DblN() => r.IsDBNull(i) ? Skip<double?>() : r.GetDouble(i++);
        public string[] List() => Json<string[]>() ?? [];
        public T? Json<T>()
        {
            if (StrN() is not { Length: > 0 } s) return default;
            // 1 行の中身が壊れていても、ほかの行は出す
            try { return JsonSerializer.Deserialize<T>(s, EngineProtocol.Json); } catch (JsonException) { return default; }
        }
        T? Skip<T>() { i++; return default; }
    }

    static readonly JsonSerializerOptions Plain = new() { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping };
    static string Text(IEnumerable<string> list) => JsonSerializer.Serialize(list.ToArray(), Plain);
    static string Ids(IEnumerable<long> ids) => JsonSerializer.Serialize(ids);
    static long Now => DateTimeOffset.UtcNow.ToUnixTimeSeconds();

    // ---- 設定（settings の 1 行の JSON。項目ごとに書く） ----

    /// <summary>設定のすべて（なければ空。生成エンジンの初期値は入らない）。</summary>
    public JsonObject Settings()
    {
        var raw = One<string>("SELECT value FROM settings WHERE key='app'");
        if (raw is null) return [];
        try { return JsonNode.Parse(raw) as JsonObject ?? throw new JsonException(); }
        catch (JsonException e) { throw new KilnSettingsBrokenException(e); }
    }

    /// <summary>1 つの項目だけを書く（ほかの項目と、こちらが知らない項目はそのまま）。name は snake_case の名前（生成エンジンの Settings と同じ）。</summary>
    public void SetSetting(string name, JsonNode? value)
    {
        Settings(); // 読めない設定の上には書かない
        Exec("""
            INSERT INTO settings(key,value) VALUES('app', json_set('{}', @1, json(@2)))
            ON CONFLICT(key) DO UPDATE SET value=json_set(value, @1, json(@2))
            """, "$." + name, value?.ToJsonString(Plain) ?? "null");
    }

    string Setting(string name) => Settings()[name] is JsonValue v && v.TryGetValue<string>(out var s) ? s.Trim() : "";

    /// <summary>画像・動画の置き場（設定の作業フォルダー。空か、なければデータの場所）。</summary>
    public string WorkDir => Setting("work_dir") is { Length: > 0 } d && Directory.Exists(d) ? d : dataDir;
    /// <summary>設定の作業フォルダーが、今は見つからない（外付けのドライブがつながっていないなど）なら、その場所。</summary>
    public string? MissingWorkDir => Setting("work_dir") is { Length: > 0 } d && !Directory.Exists(d) ? d : null;
    public string ImagesDir => Path.Combine(WorkDir, "images");
    public string VideosDir => Path.Combine(WorkDir, "videos");

    /// <summary>ComfyUI の models フォルダー（ポータブル版の外側を選んであれば、中の ComfyUI\models）。</summary>
    public string? ModelsRoot
    {
        get
        {
            if (Setting("comfy_dir") is not { Length: > 0 } d) return null;
            var (outer, inner) = (Path.Combine(d, "models"), Path.Combine(d, "ComfyUI", "models"));
            return !Directory.Exists(outer) && Directory.Exists(inner) ? inner : outer;
        }
    }

    public string? ArchiveRoot => Setting("model_archive_dir") is { Length: > 0 } d ? d : null;

    // ---- 生成した画像 ----

    const string ImageColumns = """
        id, run_id, path, verdict, reasons, seed, positive, negative, checkpoint, width, height, rating, created_at, tags, upscaled,
        steps, cfg, sampler, scheduler, loras, review, init_image, init_denoise, marks
        """;

    static KilnImage ReadImage(Row r) => new()
    {
        Id = r.Long(), RunId = r.LongN(), Path = r.Str(), Verdict = r.Str(), Reasons = r.List(), Seed = (ulong?)r.LongN(),
        Positive = r.Str(), Negative = r.Str(), Checkpoint = r.StrN(), Width = r.Int(), Height = r.Int(), Rating = r.Int(), CreatedAt = r.Long(),
        Tags = r.List(), Upscaled = r.StrN(), Steps = r.IntN(), Cfg = r.DblN(), Sampler = r.StrN(), Scheduler = r.StrN(), Loras = r.List(),
        Review = r.Json<JsonElement?>(), InitImage = r.StrN(), InitDenoise = r.DblN(),
        Marks = [.. r.List().Where(m => m != "飽きた")], // 2026-11-20 になくした印
    };

    public KilnImage? Image(long id) => Many($"SELECT {ImageColumns} FROM images WHERE id=@1", ReadImage, id).FirstOrDefault();

    public List<KilnImage> Images(IEnumerable<long> ids)
    {
        var want = ids.ToArray();
        var map = Many($"SELECT {ImageColumns} FROM images WHERE id IN (SELECT value FROM json_each(@1))", ReadImage, Ids(want)).ToDictionary(i => i.Id);
        return [.. want.Where(map.ContainsKey).Select(i => map[i])];
    }

    static string StarSql(int[] stars) => stars.Length == 0 ? "" :
        " AND (" + string.Join(" OR ", stars.Distinct().Select(n => n <= 0 ? "rating=0" : n >= KilnImage.God ? $"rating>={KilnImage.God}" : $"rating={n}")) + ")";

    static string? Day(string? d) => DateOnly.TryParseExact(d, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out _) ? d : null;

    static string[] Terms(string text) => [.. text.Split([' ', '　'], StringSplitOptions.RemoveEmptyEntries).Take(8)
        .Select(t => "%" + t.Replace("\\", "\\\\").Replace("%", "\\%").Replace("_", "\\_") + "%")];

    /// <summary>生成結果に並べるもの（新しい順）。</summary>
    public List<OutItem> Out(OutFilter f, int limit)
    {
        var want = f.Tags.Select(PromptTags.Normalize).Where(t => t.Length > 0).ToArray();
        var day = Day(f.Day);
        var terms = Terms(f.Text);
        object?[] args = [day, .. terms];
        var items = new List<OutItem>();
        string Where(string date, string[] columns)
        {
            var sql = day is null ? "" : $" AND date({date},'unixepoch','localtime')=@1";
            for (var i = 0; i < terms.Length; i++) sql += " AND (" + string.Join(" OR ", columns.Select(c => $"{c} LIKE @{i + 2} ESCAPE '\\'")) + ")";
            return sql;
        }
        bool Has(string prompt, string[] tagger)
        {
            if (want.Length == 0) return true;
            var have = PromptTags.OfImage(prompt, tagger);
            return want.All(have.Contains);
        }
        if (f.Tab is not (OutTab.Refs or OutTab.Clips))
        {
            var verdict = f.Tab switch
            {
                OutTab.Rejected => "verdict IN ('cracked','bisque')",
                OutTab.Explore => "combo IS NOT NULL AND instr(reasons,'生成に失敗')=0",
                _ => "verdict='fired'",
            };
            var sql = $"SELECT {ImageColumns} FROM images WHERE file_deleted=0 AND {verdict}{StarSql(f.Stars)}{Where("created_at", ["positive", "checkpoint", "loras"])} ORDER BY created_at DESC, id DESC";
            if (want.Length == 0) sql += " LIMIT " + limit.ToString(CultureInfo.InvariantCulture);
            items.AddRange(Many(sql, ReadImage, args).Where(i => Has(i.Positive, i.Tags)).Take(limit).Select(i => new OutItem(i, null)));
        }
        if (f.Tab is OutTab.Refs or OutTab.All && f.Stars.Length == 0)
        {
            var dir = ImagesDir;
            // 保存した時刻が同じもの（投稿をまとめて保存した）は、投稿に並んだ順
            items.AddRange(Many($"SELECT {RefColumns} FROM refs WHERE 1=1{Where("saved_at", ["prompt", "author", "gen"])} ORDER BY saved_at DESC, post_id, CAST(source_id AS INTEGER), id", r => ReadRef(r, dir), args)
                .Where(i => Has(i.Prompt, [])).Take(limit).Select(i => new OutItem(null, i)));
        }
        return [.. items.OrderByDescending(i => i.At).Take(limit)];
    }

    /// <summary>絞り込みの候補のタグ（多い順）。</summary>
    public List<(string Tag, int Count)> OutTags(OutFilter f, int max)
    {
        var counts = new Dictionary<string, int>();
        foreach (var i in Out(f, int.MaxValue))
            foreach (var t in i.Image is { } g ? PromptTags.OfImage(g.Positive, g.Tags) : PromptTags.OfImage(i.Ref!.Prompt))
                counts[t] = counts.GetValueOrDefault(t) + 1;
        foreach (var t in f.Tags) counts.Remove(PromptTags.Normalize(t));
        return [.. counts.OrderByDescending(c => c.Value).ThenBy(c => c.Key, StringComparer.Ordinal).Take(max).Select(c => (c.Key, c.Value))];
    }

    public OutCounts Counts() => Many("""
        SELECT (SELECT COUNT(*) FROM images WHERE verdict='fired' AND file_deleted=0), (SELECT COUNT(*) FROM refs),
               (SELECT COUNT(*) FROM images WHERE combo IS NOT NULL AND instr(reasons,'生成に失敗')=0 AND file_deleted=0),
               (SELECT COUNT(*) FROM clips WHERE file_deleted=0 AND verdict='shaped'),
               (SELECT COUNT(*) FROM images WHERE verdict IN ('cracked','bisque') AND file_deleted=0)
        """, r => new OutCounts(r.Int(), r.Int(), r.Int(), r.Int(), r.Int()))[0];

    /// <summary>★を付けていない画像の数（失敗の判定のものと、library〈生成作品の置き場〉の中のものは数えない）。</summary>
    public int CountUnrated(string? library) => (int)One<long>("""
        SELECT COUNT(*) FROM images WHERE file_deleted=0 AND verdict='fired' AND rating=0
          AND (@1 IS NULL OR substr(replace(path,'/','\'),1,length(@1)) != @1 COLLATE NOCASE)
        """, library is null ? null : library.TrimEnd('\\') + "\\");

    public bool SetRating(long id, int rating) => Exec("UPDATE images SET rating=@2 WHERE id=@1", id, Math.Clamp(rating, 0, KilnImage.God)) == 1;

    /// <summary>採用・除外を手で直す。</summary>
    public bool SetVerdict(long id, string verdict)
    {
        if (verdict is not ("fired" or "cracked" or "bisque")) throw new ArgumentException("判定の値が正しくありません", nameof(verdict));
        return Exec("UPDATE images SET verdict=@2 WHERE id=@1", id, verdict) == 1;
    }

    public bool SetMarks(long id, IEnumerable<string> marks)
    {
        var list = marks.Select(m => m.Trim()).Where(m => m.Length > 0).Select(m => m.Length > 40 ? m[..(char.IsHighSurrogate(m[39]) ? 39 : 40)] : m).Distinct().ToArray();
        return Exec("UPDATE images SET marks=@2 WHERE id=@1", id, list.Length > 0 ? Text(list) : null) == 1;
    }

    /// <summary>★のない、before より前の除外した画像（片付ける候補）。</summary>
    public List<KilnImage> OldRejected(DateTimeOffset before) => Many(
        $"SELECT {ImageColumns} FROM images WHERE file_deleted=0 AND verdict IN ('cracked','bisque') AND rating=0 AND created_at<@1 ORDER BY id",
        ReadImage, before.ToUnixTimeSeconds());

    public int MarkImagesDeleted(IEnumerable<long> ids) =>
        Exec("UPDATE images SET file_deleted=1, upscaled=NULL WHERE id IN (SELECT value FROM json_each(@1))", Ids(ids));

    /// <summary>画像のファイルを移したあと、記録の場所を書き換える（元の画像・拡大後・動画のもとの画像）。</summary>
    public bool MoveImage(string from, string to) => Write(c =>
    {
        var n = 0;
        foreach (var sql in (string[])["UPDATE images SET path=@2 WHERE path=@1", "UPDATE images SET upscaled=@2 WHERE upscaled=@1",
                     "UPDATE images SET init_image=@2 WHERE init_image=@1", "UPDATE clips SET source_path=@2 WHERE source_path=@1"])
        {
            using var cmd = Cmd(c, sql, [from, to]);
            n += cmd.ExecuteNonQuery();
        }
        return n > 0;
    });

    public bool MoveClip(string from, string to) => Exec("UPDATE clips SET path=@2 WHERE path=@1", from, to) > 0;

    /// <summary>判定の記録を CSV に書き出す（数を返す）。</summary>
    public int ExportTrainingCsv(string file)
    {
        static string Esc(string s) => s.AsSpan().IndexOfAny(",\"\n") >= 0 ? "\"" + s.Replace("\"", "\"\"") + "\"" : s;
        var rows = Many("SELECT path, COALESCE(auto_verdict,verdict), verdict, rating, reasons FROM images ORDER BY id",
            r => (Path: r.Str(), Auto: r.Str(), Final: r.Str(), Rating: r.Int(), Reasons: r.List()));
        File.WriteAllText(file, "path,auto_verdict,verdict,corrected,rating,reasons\n" + string.Concat(rows.Select(r =>
            $"{Esc(r.Path)},{r.Auto},{r.Final},{(r.Auto == r.Final ? 0 : 1)},{r.Rating},{Esc(string.Join(" / ", r.Reasons))}\n")));
        return rows.Count;
    }

    // ---- 組み合わせ探索・使った回数 ----

    public List<KilnExploreRun> ExploreRuns() => Many("""
        SELECT r.id, r.prompt, r.status, r.created_at, r.finished_at, COUNT(i.id),
               COALESCE(SUM(i.verdict='fired'),0), COALESCE(SUM(i.verdict='cracked'),0), COALESCE(SUM(i.rating>0),0), COALESCE(SUM(i.verdict='fired' AND i.rating=0),0)
        FROM runs r LEFT JOIN images i ON i.run_id=r.id AND i.combo IS NOT NULL AND instr(i.reasons,'生成に失敗')=0
        WHERE r.explore IS NOT NULL GROUP BY r.id ORDER BY r.created_at DESC, r.id DESC
        """, r => new KilnExploreRun(r.Long(), r.Str(), r.Str(), r.Long(), r.LongN(), r.Int(), r.Int(), r.Int(), r.Int(), r.Int()));

    /// <summary>モデル・LoRA の名前を比べる形（フォルダーと拡張子を除いた小文字）。</summary>
    public static string UsageKey(string name)
    {
        var file = name[(name.LastIndexOfAny(['/', '\\']) + 1)..].Trim();
        var dot = file.LastIndexOf('.');
        return (dot > 0 ? file[..dot] : file).ToLowerInvariant();
    }

    /// <summary>この LoRA を使って生成した画像（採用したものを先に、新しい順）。2026-12-22 ユーザー希望「プロンプトのLoRAではそれを使って生成した画像も出したい」。</summary>
    public List<KilnImage> ImagesWithLora(string lora, int limit) => ImagesWith("loras", lora, limit, i => i.Loras);

    /// <summary>このモデル（チェックポイント）で生成した画像（採用したものを先に、新しい順）。モデルの画面の詳細に出す。</summary>
    public List<KilnImage> ImagesWithCheckpoint(string checkpoint, int limit) => ImagesWith("checkpoint", checkpoint, limit, i => i.Checkpoint is { } c ? [c] : []);

    List<KilnImage> ImagesWith(string column, string name, int limit, Func<KilnImage, IEnumerable<string>> names)
    {
        if (UsageKey(name) is not { Length: > 0 } key) return [];
        var like = "%" + key.Replace("\\", "\\\\").Replace("%", "\\%").Replace("_", "\\_") + "%";
        return [.. Many($"SELECT {ImageColumns} FROM images WHERE file_deleted=0 AND instr(reasons,'生成に失敗')=0 AND {column} LIKE @1 ESCAPE '\\' ORDER BY verdict='fired' DESC, created_at DESC, id DESC LIMIT @2",
                ReadImage, like, limit * 4)
            .Where(i => names(i).Any(n => UsageKey(n) == key)).Take(limit)];
    }

    public Dictionary<string, KilnUse> Usage()
    {
        var map = new Dictionary<string, KilnUse>();
        void Add(string name, int images, int fired, int clips, long at)
        {
            if (UsageKey(name) is not { Length: > 0 } k) return;
            var u = map.GetValueOrDefault(k) ?? new KilnUse(k, 0, 0, 0, 0);
            map[k] = u with { Images = u.Images + images, Fired = u.Fired + fired, Clips = u.Clips + clips, LastUsed = Math.Max(u.LastUsed, at) };
        }
        foreach (var (model, loras, fired, at) in Many("SELECT checkpoint, loras, verdict='fired', created_at FROM images WHERE instr(reasons,'生成に失敗')=0",
                     r => (r.Str(), r.List(), r.Int(), r.Long())))
            foreach (var n in loras.Prepend(model).DistinctBy(UsageKey)) Add(n, 1, fired, 0, at); // 同じ 1 枚で 2 回数えない
        foreach (var (m, at) in Many("SELECT model, created_at FROM clips WHERE model IS NOT NULL", r => (r.Str(), r.Long()))) Add(m, 0, 0, 1, at);
        return map;
    }

    // ---- 参考画像 ----

    const string RefColumns = "id, source, source_id, post_id, page_url, file, thumb, width, height, author, base_model, prompt, negative, gen, saved_at, favorite_at";

    static KilnRef ReadRef(Row r, string images) => new()
    {
        Id = r.Long(), Source = r.Str(), SourceId = r.Str(), PostId = r.StrN(), PageUrl = r.Str(), File = Path.GetFullPath(r.Str(), images),
        Thumb = r.StrN() is { } t ? Path.GetFullPath(t, images) : null, Width = r.Int(), Height = r.Int(), Author = r.StrN(), BaseModel = r.Str(),
        Prompt = r.Str(), Negative = r.Str(), Gen = r.Json<KilnGen>(), SavedAt = r.Long(), FavoriteAt = r.LongN(),
    };

    public List<KilnRef> Refs(IEnumerable<long>? ids = null)
    {
        var dir = ImagesDir;
        return Many($"SELECT {RefColumns} FROM refs WHERE @1 IS NULL OR id IN (SELECT value FROM json_each(@1)) ORDER BY saved_at DESC, post_id, CAST(source_id AS INTEGER), id",
            r => ReadRef(r, dir), ids is null ? null : Ids(ids));
    }

    /// <summary>ファイルの記録（画像は拡大後も。参考画像の場所は、画像のフォルダーからの相対でも残っている）。なければどれも null。</summary>
    public (KilnImage? Image, KilnRef? Ref, KilnClip? Clip) Find(string path)
    {
        if (Many($"SELECT {ImageColumns} FROM images WHERE path=@1 COLLATE NOCASE OR upscaled=@1 COLLATE NOCASE LIMIT 1", ReadImage, path) is [var image])
            return (image, null, null);
        if (Many($"SELECT {ClipColumns} FROM clips WHERE path=@1 COLLATE NOCASE LIMIT 1", ReadClip, path) is [var clip])
            return (null, null, clip);
        var dir = ImagesDir;
        return (null, Many($"SELECT {RefColumns} FROM refs WHERE replace(file,'/','\\') COLLATE NOCASE IN (@1,@2) LIMIT 1", r => ReadRef(r, dir), path, Path.GetRelativePath(dir, path)).FirstOrDefault(), null);
    }

    public int SetRefFavorite(IEnumerable<long> ids, bool on) => on
        ? Exec("UPDATE refs SET favorite_at=@2 WHERE favorite_at IS NULL AND id IN (SELECT value FROM json_each(@1))", Ids(ids), Now)
        : Exec("UPDATE refs SET favorite_at=NULL WHERE id IN (SELECT value FROM json_each(@1))", Ids(ids));

    public KilnRefPost? RefPost(KilnRef r) => r.PostId is null ? null : Many(
        "SELECT title, detail, tags, published_at, author FROM ref_posts WHERE source=@1 AND post_id=@2",
        x => new KilnRefPost(x.Str(), x.Str(), x.List(), x.StrN(), x.StrN()), r.Source, r.PostId).FirstOrDefault();

    /// <summary>参考画像の記録を消す（ファイルは <see cref="KilnFiles"/> が扱う）。</summary>
    public int DeleteRefs(IEnumerable<long> ids) => Exec("DELETE FROM refs WHERE id IN (SELECT value FROM json_each(@1))", Ids(ids));

    // ---- 保存したプロンプト・ワイルドカード・キャラクター ----

    public List<KilnRecipe> Recipes() => Many(
        "SELECT id, name, body, base_model, tags, note, rating, uses, updated_at FROM recipes ORDER BY updated_at DESC, id DESC",
        r => new KilnRecipe(r.Long(), r.Str(), r.Str(), r.Str(), r.List(), r.Str(), r.Int(), r.Int(), r.Long()));

    /// <summary>保存する（Id が 0 なら新しく足す）。番号を返す。</summary>
    public long SaveRecipe(KilnRecipe r)
    {
        object?[] args = [r.Id, r.Name.Trim(), r.Body, r.BaseModel, Text(r.Tags), r.Note, Math.Clamp(r.Rating, 0, 5), Now];
        if (r.Id == 0) return One<long>("INSERT INTO recipes(name,body,base_model,tags,note,rating,updated_at) VALUES(@2,@3,@4,@5,@6,@7,@8) RETURNING id", args);
        Exec("UPDATE recipes SET name=@2,body=@3,base_model=@4,tags=@5,note=@6,rating=@7,updated_at=@8 WHERE id=@1", args);
        return r.Id;
    }

    public void DeleteRecipe(long id) => Exec("DELETE FROM recipes WHERE id=@1", id);
    public void UseRecipe(long id) => Exec("UPDATE recipes SET uses=uses+1, updated_at=@2 WHERE id=@1", id, Now);

    /// <summary>取り込んだ ComfyUI のワークフロー（名前順）。</summary>
    public List<(long Id, string Name)> Workflows() => [.. Many("SELECT id, name FROM workflows ORDER BY name", r => (r.Long(), r.Str()))];

    /// <summary>ワイルドカードの一覧（並べ替えた順。ないものは名前順で後ろ）。</summary>
    public List<KilnWildcard> Wildcards()
    {
        var order = (Settings()["wildcard_order"] as JsonArray ?? []).Select(n => n?.ToString() ?? "").ToList();
        int At(string name) => order.FindIndex(o => o.Equals(name, StringComparison.OrdinalIgnoreCase)) is >= 0 and var i ? i : int.MaxValue;
        return [.. Many("SELECT name, items FROM wildcards ORDER BY name", r => new KilnWildcard(r.Str(), r.List())).OrderBy(w => At(w.Name))];
    }

    /// <summary>保存する（中身が空なら消す）。</summary>
    public void SaveWildcard(string name, IEnumerable<string> items)
    {
        var clean = items.Select(i => i.Trim()).Where(i => i.Length > 0).Distinct().ToArray();
        if (clean.Length == 0) Exec("DELETE FROM wildcards WHERE name=@1", name);
        else Exec("INSERT INTO wildcards(name,items) VALUES(@1,@2) ON CONFLICT(name) DO UPDATE SET items=excluded.items", name, Text(clean));
    }

    public List<KilnCharacter> Characters() => Many(
        "SELECT id, name, base_model, tags, loras, checkpoint, note, updated_at FROM characters ORDER BY name, id",
        r => new KilnCharacter(r.Long(), r.Str(), r.Str(), r.Str(), r.Json<KilnLora[]>() ?? [], r.StrN(), r.Str(), r.Long()));

    public long SaveCharacter(KilnCharacter c)
    {
        object?[] args = [c.Id, c.Name.Trim(), c.BaseModel, c.Tags.Trim(), JsonSerializer.Serialize(c.Loras, EngineProtocol.Json),
            string.IsNullOrWhiteSpace(c.Checkpoint) ? null : c.Checkpoint.Trim(), c.Note, Now];
        if (c.Id == 0) return One<long>("INSERT INTO characters(name,base_model,tags,loras,checkpoint,note,updated_at) VALUES(@2,@3,@4,@5,@6,@7,@8) RETURNING id", args);
        Exec("UPDATE characters SET name=@2,base_model=@3,tags=@4,loras=@5,checkpoint=@6,note=@7,updated_at=@8 WHERE id=@1", args);
        return c.Id;
    }

    public void DeleteCharacter(long id) => Exec("DELETE FROM characters WHERE id=@1", id);

    // ---- 動画 ----

    const string ClipColumns = """
        id, source_kind, source_id, source_path, path, thumb_path, last_frame_path, width, height, frames, fps, tier, model, motion, seed,
        verdict, reasons, adopted, rating, elapsed_ms, created_at
        """;

    static KilnClip ReadClip(Row r) => new()
    {
        Id = r.Long(), SourceKind = r.Str(), SourceId = r.LongN(), SourcePath = r.StrN(), Path = r.Str(), Thumb = r.StrN(), LastFrame = r.StrN(),
        Width = r.Int(), Height = r.Int(), Frames = r.Int(), Fps = r.Int(), Tier = r.Str(), Model = r.StrN(), Motion = r.Str(), Seed = r.LongN(),
        Verdict = r.Str(), Reasons = r.List(), Adopted = r.Int() != 0, Rating = r.Int(), ElapsedMs = r.LongN(), CreatedAt = r.Long(),
    };

    public List<KilnClip> Clips(string verdict = "shaped", long? image = null, int limit = 500) => Many(
        $"SELECT {ClipColumns} FROM clips WHERE file_deleted=0 AND verdict=@1 AND (@2 IS NULL OR (source_kind='image' AND source_id=@2)) ORDER BY id DESC LIMIT @3",
        ReadClip, verdict, image, limit);

    public void SetClipVerdict(long id, string verdict) =>
        Exec("UPDATE clips SET verdict=@2, adopted=CASE WHEN @2='slumped' THEN 0 ELSE adopted END WHERE id=@1 AND verdict!='failed'", id, verdict);

    public void SetClipAdopted(long id, bool on) =>
        Exec("UPDATE clips SET adopted=@2, verdict=CASE WHEN @2=1 THEN 'shaped' ELSE verdict END WHERE id=@1 AND verdict!='failed'", id, on ? 1 : 0);

    public void SetClipRating(long id, int rating) => Exec("UPDATE clips SET rating=@2 WHERE id=@1", id, Math.Clamp(rating, 0, 5));

    /// <summary>★も採用もない不良の動画（片付ける候補）。</summary>
    public List<KilnClip> SlumpedClips() => Many($"SELECT {ClipColumns} FROM clips WHERE verdict='slumped' AND file_deleted=0 AND adopted=0 AND rating=0", ReadClip);

    public int MarkClipsDeleted(IEnumerable<long> ids) => Exec("UPDATE clips SET file_deleted=1 WHERE id IN (SELECT value FROM json_each(@1))", Ids(ids));

    // ---- 予約（読むだけ） ----

    public List<KilnQueueItem> Queue(int finished = 20) => Many("""
        SELECT * FROM (SELECT id, label, target, status, scheduled_at, run_id, message, created_at, kind FROM queue WHERE status IN ('running','pending') ORDER BY status='pending', position)
        UNION ALL
        SELECT * FROM (SELECT id, label, target, status, scheduled_at, run_id, message, created_at, kind FROM queue WHERE status NOT IN ('running','pending') ORDER BY id DESC LIMIT @1)
        """, r => new KilnQueueItem(r.Long(), r.Str(), r.Int(), r.Str(), r.LongN(), r.LongN(), r.StrN(), r.Long(), r.Str()), finished);

    /// <summary>ほかのアプリの依頼（受け付けの番号で引く）。なければ null。画像は、品質の確かめを通ったものだけ。</summary>
    public KilnAppJob? AppJob(string job)
    {
        List<KilnAppImage> images = Many("SELECT path, width, height, seed FROM app_images WHERE job=@1 AND verdict='fired' ORDER BY id", r => new KilnAppImage(r.Str(), r.Int(), r.Int(), r.Long()), job);
        return Many("""
            SELECT a.app, a.queue_id, a.run_id, a.message, COALESCE(q.target, r.target, 0), q.status, q.message, r.status,
                   (SELECT COUNT(*) FROM queue p WHERE p.status='running' OR p.status='pending' AND p.position < q.position)
            FROM app_jobs a LEFT JOIN queue q ON q.id=a.queue_id LEFT JOIN runs r ON r.id=a.run_id WHERE a.job=@1
            """, r => new KilnAppJob(r.Str(), r.Long(), r.LongN(), r.StrN(), r.Int(), r.StrN(), r.StrN(), r.StrN(), r.Int(), images), job).FirstOrDefault();
    }

    public bool QueuePaused => One<string>("SELECT value FROM settings WHERE key='queue_paused'") == "1";

    /// <summary>
    /// 次に生成エンジンを起こす時刻（時刻を決めた予約。過ぎていればその時刻のまま）。一時停止中・予約なしなら null。
    /// 時刻を決めていない予約は、足したときに生成エンジンが動いているので見ない。
    /// </summary>
    public DateTimeOffset? NextScheduled()
    {
        if (QueuePaused) return null;
        var t = One<long>("SELECT MIN(scheduled_at) FROM queue WHERE status='pending' AND scheduled_at IS NOT NULL");
        return t > 0 ? DateTimeOffset.FromUnixTimeSeconds(t) : null;
    }
}
