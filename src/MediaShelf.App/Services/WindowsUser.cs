using System.Windows;
using System.Windows.Interop;
using Windows.Security.Credentials.UI;

namespace MediaShelf.App.Services;

/// <summary>Windows にサインインしている本人かを、Windows Hello（顔・指紋・Windows の PIN）で確かめる。</summary>
internal static class WindowsUser
{
    /// <summary>確かめられたら null、だめなら画面に出す理由。</summary>
    public static async Task<string?> VerifyAsync(Window? owner, string reason)
    {
        try
        {
            if (owner is null || await UserConsentVerifier.CheckAvailabilityAsync() != UserConsentVerifierAvailability.Available)
                return "Windows Hello（顔・指紋・PIN）を使えないので、確かめられません。Windows の設定の「サインイン オプション」で PIN を決めてから、もう一度押してください";
            var result = await UserConsentVerifierInterop.RequestVerificationForWindowAsync(new WindowInteropHelper(owner).Handle, reason);
            return result == UserConsentVerificationResult.Verified ? null : "確かめられなかったので、鍵はそのままです";
        }
        catch (Exception ex) when (ex is System.Runtime.InteropServices.COMException or InvalidOperationException)
        {
            return "Windows で確かめられませんでした: " + ex.Message;
        }
    }
}
