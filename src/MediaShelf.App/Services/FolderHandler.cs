using System.Diagnostics;
using System.IO;
using Microsoft.Win32;

namespace MediaShelf.App.Services;

/// <summary>
/// エクスプローラーの代わりに、フォルダーと Win+E を MediaShelf で開く登録（2026-12-16 ユーザー希望「エクスプローラー化したい。（フォルダをMediaShelfで開く、Win＋EでMediaShelfを開く）」）。
/// 利用者ごと（HKCU\Software\Classes）の、フォルダーの「開く」と Win+E の受け口に書く。前にあった値（ほかのアプリの登録も）は控えておき、外すとそのとおりに戻す。
/// MediaShelf が出せないもの（コントロールパネル・ごみ箱など）は、エクスプローラーに渡す（<see cref="FolderArgument"/>）。
/// </summary>
public static class FolderHandler
{
    /// <summary>フォルダーの「開く」（エクスプローラーの外からフォルダーを開くときに Windows が使う）。</summary>
    private static readonly string[] FolderKeys = [@"Classes\Folder\shell\open\command", @"Classes\Folder\shell\explore\command"];

    /// <summary>Win+E・タスクバーのエクスプローラーの受け口。</summary>
    private static readonly string[] WinEKeys = [@"Classes\CLSID\{52205fd8-5dfb-447d-801a-d0b52f2e83e1}\shell\opennewwindow\command"];

    /// <summary>書く 2 つの値。DelegateExecute は、Windows のふだんの受け口（HKLM）を使わせないために空にする。</summary>
    private static readonly string[] ValueNames = ["", "DelegateExecute"];

    private const string BackupKey = @"MediaShelf\FolderHandler";

    public static string FolderCommand(string exe) => $"\"{exe}\" {FolderArgument.Open} \"%1\"";

    public static string WinECommand(string exe) => $"\"{exe}\" {FolderArgument.Home}";

    public static bool OpensFolders(RegistryKey software) => FolderKeys.All(k => IsOurs(software, k));

    public static bool OpensWinE(RegistryKey software) => WinEKeys.All(k => IsOurs(software, k));

    public static void SetFolders(RegistryKey software, string exe, bool on) => Set(software, FolderKeys, FolderCommand(exe), on);

    public static void SetWinE(RegistryKey software, string exe, bool on) => Set(software, WinEKeys, WinECommand(exe), on);

    /// <summary>今、フォルダーを受け持っているほかのアプリの名前（なければ null。エクスプローラーのまま）。</summary>
    public static string? OtherFolderApp(RegistryKey software) => OtherApp(software, FolderKeys[0]);

    public static string? OtherWinEApp(RegistryKey software) => OtherApp(software, WinEKeys[0]);

    private static string? OtherApp(RegistryKey software, string key)
    {
        using var command = software.OpenSubKey(key);
        if (command?.GetValue("") is not string { Length: > 0 } text || IsOurCommand(text))
            return null;
        var exe = text.StartsWith('"') ? text[1..].Split('"')[0] : text.Split(' ')[0];
        return Path.GetFileNameWithoutExtension(exe) is { Length: > 0 } name ? name : null;
    }

    private static bool IsOurs(RegistryKey software, string key)
    {
        using var command = software.OpenSubKey(key);
        return command?.GetValue("") is string text && IsOurCommand(text);
    }

    private static bool IsOurCommand(string command) =>
        command.Contains("MediaShelf.exe\" " + FolderArgument.Open, StringComparison.OrdinalIgnoreCase)
        || command.Contains("MediaShelf.exe\" " + FolderArgument.Home, StringComparison.OrdinalIgnoreCase);

    private static void Set(RegistryKey software, string[] keys, string command, bool on)
    {
        foreach (var key in keys)
        {
            if (on)
            {
                if (!IsOurs(software, key)) // もう自分の登録なら、控えを上書きしない
                    Save(software, key);
                using var target = software.CreateSubKey(key);
                target.SetValue("", command);
                target.SetValue("DelegateExecute", "");
            }
            else
            {
                if (IsOurs(software, key)) // あとからほかのアプリが登録していたら、触らない
                    Restore(software, key);
                software.DeleteSubKeyTree(BackupOf(key), throwOnMissingSubKey: false);
            }
        }
        if (!on)
            PruneEmpty(software, BackupKey);
    }

    private static string BackupOf(string key) => $@"{BackupKey}\{key.Replace('\\', '|')}";

    /// <summary>前の値を控える（なかった値は「なかった」と分かるように、書かない）。</summary>
    private static void Save(RegistryKey software, string key)
    {
        software.DeleteSubKeyTree(BackupOf(key), throwOnMissingSubKey: false);
        using var backup = software.CreateSubKey(BackupOf(key));
        using var current = software.OpenSubKey(key);
        if (current is null)
            return;
        var had = current.GetValueNames();
        foreach (var name in ValueNames.Where(n => had.Contains(n, StringComparer.OrdinalIgnoreCase)))
            backup.SetValue(name.Length == 0 ? "Default" : name, current.GetValue(name, null, RegistryValueOptions.DoNotExpandEnvironmentNames)!, current.GetValueKind(name));
    }

    private static void Restore(RegistryKey software, string key)
    {
        using (var target = software.CreateSubKey(key))
        using (var backup = software.OpenSubKey(BackupOf(key)))
        {
            foreach (var name in ValueNames)
            {
                var saved = name.Length == 0 ? "Default" : name;
                if (backup?.GetValue(saved, null, RegistryValueOptions.DoNotExpandEnvironmentNames) is { } value)
                    target.SetValue(name, value, backup.GetValueKind(saved));
                else
                    target.DeleteValue(name, throwOnMissingValue: false);
            }
        }
        PruneEmpty(software, key);
    }

    /// <summary>空になったキーを、下から順に消す（Classes と Classes\CLSID は残す。ほかの値が入っていれば、そこでやめる）。</summary>
    private static void PruneEmpty(RegistryKey software, string key)
    {
        while (key is not ("" or "Classes" or @"Classes\CLSID"))
        {
            using (var at = software.OpenSubKey(key))
                if (at is { } found && (found.SubKeyCount > 0 || found.ValueCount > 0))
                    return;
            software.DeleteSubKey(key, throwOnMissingSubKey: false);
            key = key[..Math.Max(0, key.LastIndexOf('\\'))];
        }
    }

    // ---- フォルダーの右クリックの「MediaShelf に追加」（2026-12-18 ユーザー希望「メディアをフォルダ右クリックで登録したりできるだろうか？
    // 本当に極限までメディアを意識しなくても使えるようにしたい」）。フォルダーの上と、フォルダーの中の何もないところ（今のフォルダー）に出す。
    // Windows 11 では「その他のオプションを確認」の中に出る（新しいメニューに直接出すには、アプリのパッケージが要る）

    /// <summary>右クリックの項目のキー（フォルダーの上・フォルダーの中の何もないところ）。</summary>
    private static readonly string[] AddMenuKeys = [@"Classes\Directory\shell\MediaShelf.AddFolder", @"Classes\Directory\Background\shell\MediaShelf.AddFolder"];

    /// <summary>利用者が右クリックの項目を外した（起動時に自動で入れ直さない）しるし。</summary>
    private const string AddMenuOffValue = "AddMenuOff";

    public const string AddMenuLabel = "MediaShelf に追加";

    public static string AddMenuCommand(string exe, bool background) => $"\"{exe}\" {FolderArgument.Add} \"{(background ? "%V" : "%1")}\"";

    public static bool HasAddMenu(RegistryKey software) => AddMenuKeys.All(k =>
    {
        using var command = software.OpenSubKey(k + @"\command");
        return command?.GetValue("") is string text && text.Contains("MediaShelf.exe\" " + FolderArgument.Add, StringComparison.OrdinalIgnoreCase);
    });

    /// <summary>右クリックの項目を入れる・外す。外したら、起動時に入れ直さないように覚える（入れたら忘れる）。</summary>
    public static void SetAddMenu(RegistryKey software, string exe, bool on)
    {
        for (var i = 0; i < AddMenuKeys.Length; i++)
        {
            if (on)
            {
                using var verb = software.CreateSubKey(AddMenuKeys[i]);
                verb.SetValue("", AddMenuLabel);
                verb.SetValue("Icon", $"\"{exe}\",0");
                using var command = verb.CreateSubKey("command");
                command.SetValue("", AddMenuCommand(exe, background: i == 1));
            }
            else
            {
                software.DeleteSubKeyTree(AddMenuKeys[i], throwOnMissingSubKey: false);
                PruneEmpty(software, AddMenuKeys[i][..AddMenuKeys[i].LastIndexOf('\\')]);
            }
        }
        if (on)
        {
            using var own = software.OpenSubKey("MediaShelf", writable: true);
            own?.DeleteValue(AddMenuOffValue, throwOnMissingValue: false);
            PruneEmpty(software, "MediaShelf");
        }
        else if (exe.Length > 0) // アンインストールで外すとき（exe なし）は覚えない
        {
            using var own = software.CreateSubKey("MediaShelf");
            own.SetValue(AddMenuOffValue, 1);
        }
    }

    /// <summary>まだ入っていなくて、利用者が外したこともなければ入れる（起動時。入れたら true）。</summary>
    public static bool EnsureAddMenu(RegistryKey software, string exe)
    {
        using (var own = software.OpenSubKey("MediaShelf"))
            if (own?.GetValue(AddMenuOffValue) is not null)
                return false;
        // 入っていても、exe の場所が変わっていれば書き直す
        using (var command = software.OpenSubKey(AddMenuKeys[0] + @"\command"))
            if (HasAddMenu(software) && command?.GetValue("") as string == AddMenuCommand(exe, background: false))
                return false;
        SetAddMenu(software, exe, on: true);
        return true;
    }

    /// <summary>この利用者の登録で、Win+E を MediaShelf で開くことになっているか（読めなければ false）。</summary>
    public static bool IsWinEOn()
    {
        try
        {
            using var software = Registry.CurrentUser.OpenSubKey("Software");
            return software is not null && OpensWinE(software);
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or System.Security.SecurityException or IOException)
        {
            return false;
        }
    }
}

/// <summary>フォルダー・Win+E で起動されたときの引数と、動いている MediaShelf へ渡す知らせ。</summary>
public static class FolderArgument
{
    public const string Open = "--open-folder";

    public const string Home = "--home";

    /// <summary>フォルダーの右クリックの「MediaShelf に追加」（2026-12-18）。</summary>
    public const string Add = "--add-folder";

    private const string AddPrefix = "<add>";

    /// <summary>動いている MediaShelf に渡す知らせ（パスに使えない文字で始め、開くファイルと見分ける）。</summary>
    public const string HomeMessage = "<home>";

    private const string FolderPrefix = "<folder>";

    private const string ThisPc = "::{20D04FE0-3AEA-1069-A2D8-08002B30309D}";

    private static readonly string[] HomePlaces = ["::{F874310E-B6B7-47DC-BC84-B9E6B38F5903}", "::{679F85CB-0220-4080-B29B-5540CC05AAB6}"];

    /// <summary>引数にある頼みごと（なければ null）。先頭は exe のパスなので見ない。</summary>
    public static string? MessageFrom(IReadOnlyList<string> args, bool skipExe = true)
    {
        for (var i = skipExe ? 1 : 0; i < args.Count; i++)
        {
            if (string.Equals(args[i], Home, StringComparison.OrdinalIgnoreCase))
                return HomeMessage;
            if (string.Equals(args[i], Open, StringComparison.OrdinalIgnoreCase) && i + 1 < args.Count)
                return MessageFor(args[i + 1]);
            if (string.Equals(args[i], Add, StringComparison.OrdinalIgnoreCase) && i + 1 < args.Count)
                return AddPrefix + (args[i + 1].EndsWith('"') ? args[i + 1].TrimEnd('"') + "\\" : args[i + 1]);
        }
        return null;
    }

    /// <summary>"C:\" は、閉じの引用符まで 1 つの引数（C:"）に読まれるので、直す。</summary>
    internal static string MessageFor(string raw)
    {
        var path = raw.EndsWith('"') ? raw.TrimEnd('"') + "\\" : raw;
        return HomePlaces.Contains(path, StringComparer.OrdinalIgnoreCase) ? HomeMessage
            : path.Equals(ThisPc, StringComparison.OrdinalIgnoreCase) ? FolderPrefix
            : FolderPrefix + path;
    }

    /// <summary>知らせのフォルダー（空はドライブの一覧。フォルダーの知らせでなければ null）。</summary>
    public static string? FolderOf(string message) =>
        message.StartsWith(FolderPrefix, StringComparison.Ordinal) ? message[FolderPrefix.Length..] : null;

    /// <summary>右クリックで「MediaShelf に追加」したフォルダー（その知らせでなければ null）。</summary>
    public static string? AddedFolderOf(string message) =>
        message.StartsWith(AddPrefix, StringComparison.Ordinal) && message.Length > AddPrefix.Length ? message[AddPrefix.Length..] : null;

    /// <summary>MediaShelf では出せない場所（コントロールパネル・ごみ箱・ライブラリなど、ディスクのフォルダーでないもの）。</summary>
    public static bool IsForExplorer(string message) => FolderOf(message) is { Length: > 0 } path && !Path.IsPathFullyQualified(path);

    /// <summary>エクスプローラーに渡す。同じものが 3 秒のうちに戻ってきたら渡し直さない（渡し合いを続けない）。</summary>
    public static bool HandToExplorer(string message, string? noteFile = null, DateTime? now = null, Action<string>? start = null)
    {
        var place = FolderOf(message)!;
        noteFile ??= Path.Combine(Path.GetTempPath(), "MediaShelf.folder-handoff.txt");
        var at = now ?? DateTime.UtcNow;
        try
        {
            if (File.Exists(noteFile) && File.ReadAllText(noteFile) == place && (at - File.GetLastWriteTimeUtc(noteFile)).Duration() < TimeSpan.FromSeconds(3))
                return false;
            File.WriteAllText(noteFile, place);
            File.SetLastWriteTimeUtc(noteFile, at);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false; // 覚えられないなら渡さない（渡し合いになるのを防げない）
        }
        (start ?? StartExplorer)(place.StartsWith("::", StringComparison.Ordinal) ? "shell:" + place : place);
        return true;
    }

    private static void StartExplorer(string place)
    {
        try
        {
            var info = new ProcessStartInfo("explorer.exe") { UseShellExecute = false };
            info.ArgumentList.Add(place);
            Process.Start(info)?.Dispose();
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            // エクスプローラーを起動できない（何もしない）
        }
    }
}
