using System.IO;
using MediaShelf.App.Services;

namespace MediaShelf.Tests;

/// <summary>設定は裏のスレッドで書く（ディスクが忙しいと、書くだけで画面が 7〜9 秒止まったため）。</summary>
public sealed class SettingsSaveTests : IDisposable
{
    private readonly TempDirectory _temp = new();

    public void Dispose() => _temp.Dispose();

    [Fact]
    public void Save_SurvivesABusyFile_AndTheLastOneWins()
    {
        var path = _temp.Combine("data", "settings.json");
        var temp = path + ".tmp";
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        // 書く先をほかのプログラムがつかんでいる間
        var store = new ViewSettingsStore(path);
        using (new FileStream(temp, FileMode.Create, FileAccess.Write, FileShare.None))
        {
            store.Save(new ViewSettings(CardSize: CardSize.Large)); // 書けない間も、例外を出さずに戻る
            Assert.True(ViewSettingsStore.Flush());
        }
        Assert.False(File.Exists(path));
        for (var i = 0; i < 50; i++)
            store.Save(new ViewSettings(CardSize: i % 2 == 0 ? CardSize.Small : CardSize.Large));
        Assert.Equal(CardSize.Large, new ViewSettingsStore(path).Load().CardSize); // 読む前に書き終える・最後のものが残る
        Assert.False(File.Exists(temp));
    }

    /// <summary>設定ファイルが壊れていたら、1 つ前の控えから始める（既定に戻って、次の保存で全部消えないように）。</summary>
    [Fact]
    public void BrokenFile_FallsBackToThePreviousOne()
    {
        var path = _temp.Combine("data", "settings.json");
        var store = new ViewSettingsStore(path);
        foreach (var size in new[] { CardSize.Large, CardSize.Small })
        {
            store.Save(new ViewSettings(CardSize: size));
            Assert.True(ViewSettingsStore.Flush());
        }
        File.WriteAllText(path, "{ \"CardSize\": ");
        Assert.Equal(CardSize.Large, new ViewSettingsStore(path).Load().CardSize);
    }

    [Fact]
    public void Stores_WithDifferentFiles_AreAllWritten()
    {
        var paths = Enumerable.Range(0, 5).Select(i => _temp.Combine($"data{i}", "settings.json")).ToList();
        foreach (var path in paths)
            new ViewSettingsStore(path).Save(new ViewSettings(CardSize: CardSize.Large));
        Assert.True(ViewSettingsStore.Flush());
        Assert.All(paths, path => Assert.True(File.Exists(path)));
    }
}
