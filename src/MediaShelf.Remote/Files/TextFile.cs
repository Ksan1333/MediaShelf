using System.Text;
using System.Text.Unicode;

namespace MediaShelf.Remote.Files;

/// <summary>文字のファイルを読む（UTF-8・UTF-16・Shift_JIS）。</summary>
public static class TextFile
{
    /// <summary>読む長さの上限。これより長いものは、初めの部分だけを見せる。</summary>
    public const int MaxBytes = 1024 * 1024;

    private static readonly Encoding ShiftJis = CodePagesEncodingProvider.Instance.GetEncoding(932)!;

    /// <summary>中身と、途中までか。文字のファイルでなければ null。</summary>
    public static (string Text, bool Cut)? Read(string path)
    {
        using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        var cut = file.Length > MaxBytes;
        var bytes = new byte[Math.Min(file.Length, MaxBytes)];
        var read = file.ReadAtLeast(bytes, bytes.Length, throwOnEndOfStream: false);
        return Decode(bytes.AsSpan(0, read), cut) is { } text ? (text, cut) : null;
    }

    internal static string? Decode(ReadOnlySpan<byte> b, bool cut)
    {
        if (b.StartsWith("﻿"u8)) return Encoding.UTF8.GetString(b[3..]);
        if (b.StartsWith((ReadOnlySpan<byte>)[0xFF, 0xFE])) return Encoding.Unicode.GetString(b[2..]);
        if (b.StartsWith((ReadOnlySpan<byte>)[0xFE, 0xFF])) return Encoding.BigEndianUnicode.GetString(b[2..]);
        if (b.Contains((byte)0)) return null;
        // 途中で切ったものは、最後の 1 文字が欠けていることがあるので除く
        var whole = b;
        for (var i = 1; cut && i <= 4 && i <= b.Length; i++)
        {
            if ((b[^i] & 0x80) == 0) break;
            if ((b[^i] & 0x40) == 0) continue;
            whole = b[..^i];
            break;
        }
        return Utf8.IsValid(whole) ? Encoding.UTF8.GetString(whole) : ShiftJis.GetString(b);
    }
}
