using System.IO;
using System.Windows;
using MediaShelf.Collecting;

namespace MediaShelf.App.Collect;

/// <summary>コミケラボの一覧がない回（C110 から）の、公式の地図と自分で入れるサークル（2027-01-01 ユーザー希望。docs/design/features/event-route.md）。</summary>
public sealed partial class ComikePage
{
    void OnMakeMaps(object sender, RoutedEventArgs e) => MakeMaps();

    void OnEmptyAdd(object sender, RoutedEventArgs e) => OpenBulk();

    /// <summary>公式の地図を読む窓を出し、使うことにした配置図を保存する。</summary>
    void MakeMaps()
    {
        if (new ComikeMapDialog(new EventFinder(root), comike, shell.OpenUri).Show(Window.GetWindow(this)) is { } read)
            _ = UseMapsAsync(read);
    }

    internal async Task UseMapsAsync(IReadOnlyList<(string Hall, ComikeMap Map)> read)
    {
        try { new ComikeFiles(root, comike.Id).SaveMaps(read); } // files の控えと変えて、ReloadAsync にホールが増えたことを気付かせる
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            status("配置図を保存できません：" + ex.Message);
            return;
        }
        maps.Clear();
        await ReloadAsync();
        status($"公式の地図から、{string.Join("・", files.Maps.Select(h => h.Name.Replace("ホール", "")))}の配置図を作りました。");
    }

    /// <summary>自分で入れたサークルを消す（お気に入りから外したあとだけ。メモと絵は、外すときに確かめている）。</summary>
    void RemoveOwn(ComikeEntry entry)
    {
        try { new ComikeFiles(root, comike.Id).RemoveOwn(entry.Circle.Id); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Text.Json.JsonException)
        {
            status("消せません：" + ex.Message);
            return;
        }
        _ = ReloadAsync();
        status($"「{entry.Name}」を、自分で入れた一覧から消しました。");
    }

    /// <summary>「イベントを足す」にコミケの回の名前を入れた：別の催しは作らず、その回の「まとめて入れる」に、写した文字を渡す。</summary>
    internal async Task AddToComikeAsync(string id, string copied)
    {
        if (!id.Equals(comike.Id, StringComparison.OrdinalIgnoreCase))
            SwitchTo(id);
        await ReloadAsync();
        OpenBulk();
        if (copied.Trim().Length == 0)
            return;
        BulkBox.Text = copied;
        BulkTask = FindBulkAsync();
        await BulkTask;
    }
}
