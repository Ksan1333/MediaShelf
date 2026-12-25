using System.Text;

namespace MediaShelf.Collecting;

/// <summary>文字の形をそろえる（壊れた文字〔片割れのサロゲート〕が入っていても投げずに、そのまま返す）。</summary>
internal static class TextForms
{
    public static string Nfkc(this string text) => In(text, NormalizationForm.FormKC);

    public static string Nfd(this string text) => In(text, NormalizationForm.FormD);

    private static string In(string text, NormalizationForm form)
    {
        try { return text.Normalize(form); }
        catch (ArgumentException) { return text; }
    }
}

public static class TextCut
{
    /// <summary>長さを切りつめる（絵文字などの 2 つで 1 字の組の真ん中では切らない）。</summary>
    public static string Cut(this string text, int length) =>
        text.Length <= length ? text : text[..(char.IsHighSurrogate(text[length - 1]) ? length - 1 : length)];
}

/// <summary>書き足しながら使う小さなファイルの読み方と書き方。</summary>
internal static class KeptText
{
    /// <summary>読めたか（ファイルがなければ読めたことにして null）。ほかのプログラムが一時つかんでいるだけなら、少し待って読み直す。</summary>
    public static bool TryRead(string path, out string? text)
    {
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                text = File.Exists(path) ? File.ReadAllText(path) : null;
                return true;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                text = null;
                if (attempt >= 4) return false;
                Thread.Sleep(50);
            }
        }
    }

    /// <summary>
    /// 書きかけで止まっても壊れないよう、別の名前に書いてから置き換える。ほかのプログラムが一時つかんでいるだけなら、少し待って書き直す。
    /// </summary>
    /// <returns>書けたか。書けなければ、呼ぶ側は手元に覚えたまま、次に書くときに合わせて書く。</returns>
    public static bool TryWrite(string path, string text)
    {
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                File.WriteAllText(path + ".tmp", text);
                File.Move(path + ".tmp", path, overwrite: true);
                return true;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                if (attempt >= 4) return false;
                Thread.Sleep(50);
            }
        }
    }

    /// <summary>壊れて読めないファイルの写しを残す。</summary>
    public static void KeepBroken(string path)
    {
        try { File.Copy(path, path + ".broken", overwrite: true); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }
}
