using Microsoft.Data.Sqlite;

namespace MediaShelf.Collecting.Tests;

/// <summary>作者の「種類」の欄をなくした（2026-12-23）。入れてあった種類は、開いたときにタグへ写す。</summary>
public class CreatorKindTests
{
    [Fact]
    public void 前に入れた種類はタグに写し_クリエイターは写さない()
    {
        using var db = new TestDb();
        var actress = db.Store.SaveCreator(null, new CreatorDraft("架空の人A", "架空のメモ", true, ["架空のタグ"], []));
        var tagged = db.Store.SaveCreator(null, new CreatorDraft("架空の人B", null, false, ["モデル"], []));
        var creator = db.Store.SaveCreator(null, new CreatorDraft("架空の人C", null, false, [], []));
        void Kind(long id, string kind)
        {
            using var c = new SqliteConnection($"Data Source={System.IO.Path.Combine(db.Folder, "test.db")};Pooling=False");
            c.Open();
            using var cmd = c.CreateCommand();
            cmd.CommandText = "UPDATE creator SET kind=$k WHERE id=$i";
            cmd.Parameters.AddWithValue("$k", kind);
            cmd.Parameters.AddWithValue("$i", id);
            Assert.Equal(1, cmd.ExecuteNonQuery());
        }
        Kind(actress, "女優");
        Kind(tagged, "モデル");
        Kind(creator, "クリエイター");

        for (var i = 0; i < 2; i++) // 2 回開いても増えない
        {
            var people = new Store(System.IO.Path.Combine(db.Folder, "test.db")).GetCreators().ToDictionary(c => c.Id);
            Assert.Equal(["女優", "架空のタグ"], people[actress].Tags.Order(StringComparer.Ordinal));
            Assert.Equal(["モデル"], people[tagged].Tags);
            Assert.Empty(people[creator].Tags);
            Assert.Equal(("架空のメモ", true), (people[actress].Memo, people[actress].Favorite));
        }
    }
}
