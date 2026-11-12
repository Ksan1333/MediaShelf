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
