using System.IO;
using MediaShelf.App.SemanticSearch;
using MediaShelf.App.Services;

namespace MediaShelf.App.Diagnostics;

/// <summary>検索の結果の見本（見本のライブラリだけに書く。文はすべて架空）。</summary>
internal static class DemoSearch
{
    public const string Words = "架空の";

    public static void Prepare(LibraryService library)
    {
        foreach (var media in library.GetMediaDefinitions().Where(m => m.Hidden))
            library.UpdateMediaDefinition(media.Id, media.Name, media.Icon, hidden: false); // 新しい DB では画像は隠してある
        var root = library.GetRoots().First(r => r.CurrentPath is not null).CurrentPath!;
        var folder = Directory.CreateDirectory(Path.Combine(root, "00_書類")).FullName;
        (string Name, string Text)[] files =
        [
            ("見本の旅行のしおり.txt", "一日目は港の町に泊まる。二日目の夕方は島へ渡り、架空の灯台から海に沈む夕日を見てから宿へ戻る。夕食は魚料理。"),
            ("見本の自己紹介_下書き.md", "学生のころに撮った架空の町の写真で、地域の写真展に入選しました。今は休みの日に海の近くを歩いています。"),
            ("見本の買い物の控え.csv", "品名,数\n架空のりんご,3\n架空のみかん,5\n"),
        ];
        foreach (var (name, text) in files)
            File.WriteAllText(Path.Combine(folder, name), text);
        library.PictureTextFactory = () => null;
        library.SemanticModelFactory = _ => new SampleModel();
        library.ReadDocuments(library.FindUnreadDocuments([folder]));
        using var model = new SampleModel();
        library.ReadPictures(model, library.FindUnreadPictures(model.ModelName));
    }

    private sealed class SampleModel : ISemanticModel
    {
        public string ModelName => "見本";

        public float[] EmbedImage(string path) => [1, 0];

        public float[] EmbedText(string text) => [1, 0];

        public void Dispose() { }
    }
}
