namespace MediaShelf.Collecting;

/// <summary>
/// 自作アプリのデータをまとめる場所（既定 %USERPROFILE%\.ksanhub）。
/// KsanHub の「場所を変更」で移していれば、ユーザーの環境変数 KSANHUB_HOME に新しい場所が入っている
/// （移した場合も %USERPROFILE%\.ksanhub は新しい場所へのジャンクションになっている）。
/// 環境変数を見るのは、渡されたホームが本物のユーザーのフォルダのときだけ（テストの一時フォルダでは見ない）。
/// </summary>
public static class KsanHome
{
    public const string EnvName = "KSANHUB_HOME";

    public static string Of(string home)
    {
        var configured = Configured();
        if (configured != null && SamePath(home, Environment.GetFolderPath(Environment.SpecialFolder.UserProfile))) return configured;
        return Path.Combine(home, ".ksanhub");
    }

    /// <summary>
    /// KsanHub のバックアップの保存先（&lt;ksanHome&gt;\KsanHub\settings.json の backupDir、なければ &lt;ksanHome&gt;\KsanHub\backups）。
    /// </summary>
    public static string BackupRoot(string ksanHome)
    {
        var hub = Path.Combine(ksanHome, "KsanHub");
        try
        {
            using var doc = System.Text.Json.JsonDocument.Parse(File.ReadAllText(Path.Combine(hub, "settings.json")).TrimStart('﻿'));
            if (doc.RootElement.ValueKind == System.Text.Json.JsonValueKind.Object
                && doc.RootElement.TryGetProperty("backupDir", out var dir)
                && dir.ValueKind == System.Text.Json.JsonValueKind.String
                && dir.GetString() is { } d && d.Trim().Length > 0)
                return d.Trim();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.Text.Json.JsonException) { }
        return Path.Combine(hub, "backups");
    }

    /// <summary>
    /// アプリが自分で作るバックアップの置き場: KsanHub のバックアップの保存先の &lt;id&gt;\app-backups
    /// （KsanHub で保存先を変えると一緒に移る）。保存先のドライブが見つからない（外付けを外しているなど）ときは null。
    /// </summary>
    public static string? AppBackups(string ksanHome, string id)
    {
        var root = BackupRoot(ksanHome);
        try
        {
            var drive = Path.GetPathRoot(Path.GetFullPath(root));
            if (string.IsNullOrEmpty(drive) || !Directory.Exists(drive)) return null;
        }
        catch (Exception e) when (e is ArgumentException or NotSupportedException or IOException) { return null; }
        return Path.Combine(root, id, "app-backups");
    }

    /// <summary>ユーザーの環境変数（なければこのプロセスのもの）。</summary>
    static string? Configured()
    {
        string? v = null;
        try { v = Environment.GetEnvironmentVariable(EnvName, EnvironmentVariableTarget.User); } catch { }
        if (string.IsNullOrWhiteSpace(v)) v = Environment.GetEnvironmentVariable(EnvName);
        return string.IsNullOrWhiteSpace(v) ? null : v.Trim().TrimEnd('\\');
    }

    static bool SamePath(string a, string b)
    {
        try { return string.Equals(Path.GetFullPath(a).TrimEnd('\\'), Path.GetFullPath(b).TrimEnd('\\'), StringComparison.OrdinalIgnoreCase); }
        catch { return false; }
    }
}
