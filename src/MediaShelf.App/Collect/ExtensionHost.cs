using System.IO;
using System.Runtime.InteropServices;
using MediaShelf.Collecting;
using Microsoft.Web.WebView2.Core;

namespace MediaShelf.App.Collect;

/// <summary>設定で拡張機能を変えたあと、いつから効くか。</summary>
public enum ExtensionStart { Now, WhenOpened, AfterRestart }

/// <summary>
/// アプリの中のブラウザーで使う Chrome の拡張機能（ADR 0025）。選んだものを集めるの作業フォルダーの extensions へ写し、ブラウザーを始めるときに入れる。
/// 1 つも使わないうちは、ブラウザーは前と同じ形（拡張機能を使えない形）で動く。
/// </summary>
internal sealed class ExtensionHost(Store store, string folder)
{
    static readonly Lock gate = new(); // 設定の画面と、サイトの画面の両方が書く

    string Root => Path.Combine(folder, "extensions");

    IReadOnlyList<UsedExtension> All => UsedExtension.FromJson(store.GetSetting(SettingKeys.Extensions));

    /// <summary>使う拡張機能（足した順）。</summary>
    public IReadOnlyList<UsedExtension> List => [.. All.Where(e => !e.IsRemoved)];

    /// <summary>この前ブラウザーを始めたときに、拡張機能を使える形にしていたか。</summary>
    public bool WasUsed => store.GetSetting(SettingKeys.ExtensionsWereOn) == "true";

    public void RememberUse(bool used)
    {
        if (used != WasUsed) store.SetSetting(SettingKeys.ExtensionsWereOn, used ? "true" : null);
    }

    void Change(Func<IReadOnlyList<UsedExtension>, IEnumerable<UsedExtension>> change)
    {
        lock (gate) store.SetSetting(SettingKeys.Extensions, UsedExtension.ToJson([.. change(All)]));
    }

    /// <summary>拡張機能を写して、使うものに足す（同じものがあれば入れ替える）。ファイルを写すので、裏で呼ぶ。</summary>
    public UsedExtension Add(ChromeExtension from)
    {
        var copy = ChromeExtensions.Copy(from, Root);
        var place = Path.GetRelativePath(Root, copy.Folder);
        var added = new UsedExtension(copy.Id, copy.Name, copy.Version, place, copy.Page, copy.ReadsAllSites);
        Change(all => all.Any(e => IsSame(e, added))
            ? all.Select(e => IsSame(e, added) ? added with { Id = added.Id.Length > 0 ? added.Id : e.Id, Added = e.Added } : e)
            : all.Append(added));
        return added;
    }

    /// <summary>使うのをやめる。ブラウザーから外すのは、次に合わせるとき（<see cref="SyncAsync"/>）。</summary>
    public void Remove(UsedExtension extension) =>
        Change(all => all.Where(e => !IsSame(e, extension) || e.Added is not null).Select(e => IsSame(e, extension) ? e with { IsRemoved = true } : e));

    static bool IsSame(UsedExtension a, UsedExtension b) => a.Id.Length > 0 && a.Id == b.Id || Path.GetDirectoryName(a.Place) == Path.GetDirectoryName(b.Place);

    /// <summary>ブラウザーに入っているものを、使うものに合わせる。入れられなかったものの名前と理由を返す。画面のスレッドで呼ぶ。</summary>
    public async Task<IReadOnlyList<string>> SyncAsync(CoreWebView2Profile profile)
    {
        var all = All;
        var installed = await profile.GetBrowserExtensionsAsync();
        var (remove, add, enable) = UsedExtension.Plan(all, [.. installed.Select(i => (i.Id, i.IsEnabled))]);
        var failed = new List<string>();
        foreach (var id in remove)
            await installed.First(i => i.Id == id).RemoveAsync();
        foreach (var id in enable)
            await installed.First(i => i.Id == id).EnableAsync(true);
        foreach (var extension in add)
        {
            try
            {
                var done = await profile.AddBrowserExtensionAsync(Path.Combine(Root, extension.Place));
                Change(now => now.Select(e => IsSame(e, extension) ? e with { Id = done.Id, Added = extension.Place } : e));
            }
            catch (Exception ex) when (ex is COMException or IOException or ArgumentException or UnauthorizedAccessException or InvalidOperationException or NotSupportedException)
            {
                failed.Add($"{extension.Name}（{ReasonOf(ex)}）");
            }
        }
        Change(now => now.Where(e => !(e.IsRemoved && all.Any(a => a.IsRemoved && IsSame(a, e)))));
        return failed;
    }

    static string ReasonOf(Exception ex) => ex.HResult switch
    {
        unchecked((int)0x80070002) => "拡張機能のファイルが見つかりません",
        unchecked((int)0x80070005) => "中のファイルの名前が使えません",
        unchecked((int)0x80004005) => "このブラウザーでは動かない拡張機能です",
        _ => ex.Message,
    };

    /// <summary>Chrome が新しい版にしたものを写し直し、使わなくなった写しを消す。写し直したものがあれば true。ディスクを読むので、裏で呼ぶ。</summary>
    public bool Refresh(string userData)
    {
        var newer = false;
        if (List.Any(e => e.Id.Length > 0))
            foreach (var inChrome in ChromeExtensions.Find(userData))
                if (List.FirstOrDefault(e => e.Id == inChrome.Id) is { } used && ChromeExtensions.IsNewer(inChrome.Version, used.Version))
                {
                    Add(inChrome);
                    newer = true;
                }
        return newer;
    }

    /// <summary>どの拡張機能も使っていない写しを消す。</summary>
    public void CleanUp()
    {
        if (!Directory.Exists(Root)) return;
        var kept = All.SelectMany(e => new[] { e.Place, e.Added }).OfType<string>().Select(p => Path.Combine(Root, p)).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var extension in Directory.GetDirectories(Root))
        {
            try
            {
                foreach (var version in Directory.GetDirectories(extension).Where(v => !kept.Contains(v)))
                    Directory.Delete(version, recursive: true);
                if (!Directory.EnumerateFileSystemEntries(extension).Any()) Directory.Delete(extension);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { } // ブラウザーがまだ使っている。次のときに消す
        }
    }
}
