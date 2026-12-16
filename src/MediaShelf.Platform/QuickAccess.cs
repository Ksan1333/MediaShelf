using System.Runtime.InteropServices;

namespace MediaShelf.Platform;

/// <summary>エクスプローラーの「クイック アクセス」にピン留めしたフォルダー。</summary>
/// <param name="Path">フルパス。</param>
/// <param name="Name">エクスプローラーに出ている名前（「デスクトップ」など）。</param>
public sealed record PinnedFolder(string Path, string Name);

/// <summary>
/// エクスプローラーのお気に入り（クイック アクセスのピン留め）を読む・付ける・外す（2026-12-16 ユーザー希望「エクスプローラーのお気に入りを引っ張ってきてほしい」）。
/// MediaShelf の中に写しを持たず、いつもエクスプローラーのものを見る（どちらで変えても同じになる）。「最近使ったフォルダー」は読まない。
/// シェルの COM は STA のスレッドが要り、応えないネットワークの場所で止まることがあるので、専用のスレッドで行い、時間で諦める。
/// </summary>
public static class QuickAccess
{
    private const string FolderId = "shell:::{679f85cb-0220-4080-b29b-5540cc05aab6}";

    /// <summary>ピン留めしたフォルダー（エクスプローラーの並びの順）。読めなければ null。ごみ箱などのディスクにない場所は入れない。</summary>
    public static IReadOnlyList<PinnedFolder>? Read(TimeSpan timeout) => OnSta<IReadOnlyList<PinnedFolder>>(shell =>
    {
        var found = new List<PinnedFolder>();
        dynamic items = shell.NameSpace(FolderId).Items();
        for (var i = 0; i < (int)items.Count; i++)
        {
            dynamic item = items.Item(i);
            if ((bool)item.IsFileSystem && (bool)item.IsFolder && item.ExtendedProperty("System.Home.IsPinned") is true && item.Path is string { Length: > 0 } path)
                found.Add(new PinnedFolder(path, item.Name as string is { Length: > 0 } name ? name : path));
        }
        return found;
    }, timeout);

    /// <summary>フォルダーをピン留めする・外す（エクスプローラーの右クリックの「クイック アクセスにピン留めする」と同じ）。できたら true。</summary>
    public static bool Set(string path, bool pinned, TimeSpan timeout) => OnSta<object>(shell =>
    {
        if (pinned)
        {
            shell.NameSpace(path).Self.InvokeVerb("pintohome");
            return true;
        }
        dynamic items = shell.NameSpace(FolderId).Items();
        for (var i = 0; i < (int)items.Count; i++)
        {
            dynamic item = items.Item(i);
            if (!string.Equals(item.Path as string, path, StringComparison.OrdinalIgnoreCase))
                continue;
            item.InvokeVerb("unpinfromhome");
            return true;
        }
        return null;
    }, timeout) is true;

    private static T? OnSta<T>(Func<dynamic, T?> body, TimeSpan timeout) where T : class
    {
        T? result = null;
        var thread = new Thread(() =>
        {
            object? shell = null;
            try
            {
                if (Type.GetTypeFromProgID("Shell.Application") is not { } type || (shell = Activator.CreateInstance(type)) is null)
                    return;
                result = body((dynamic)shell);
            }
            catch (Exception ex) when (ex is COMException or Microsoft.CSharp.RuntimeBinder.RuntimeBinderException or InvalidCastException or UnauthorizedAccessException)
            {
                result = null; // シェルが応えない・知らない形の項目
            }
            finally
            {
                if (shell is not null)
                    Marshal.FinalReleaseComObject(shell);
            }
        }) { IsBackground = true, Name = "QuickAccess" };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        return thread.Join(timeout) ? result : null;
    }
}
