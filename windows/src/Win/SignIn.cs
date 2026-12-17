// MyDock for Windows: shows that the person at the PC is its owner, before Customise opens (the Mac's Touch ID or password).
// Windows Hello (face, finger or PIN) where it is set up, otherwise Windows' own password box. MyDock never keeps what is
// typed: it is checked by Windows and wiped.

using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text;
using Windows.Security.Credentials.UI;

namespace MyDock.Win;

public static class SignIn
{
    public static async Task<bool> Ask(IntPtr hwnd)
    {
        N.SetForegroundWindow(hwnd); // so Windows' question opens in front
        try
        {
            if (await UserConsentVerifier.CheckAvailabilityAsync() == UserConsentVerifierAvailability.Available)
            {
                var r = await UserConsentVerifierInterop.RequestVerificationForWindowAsync(hwnd, "Open Customise");
                if (r == UserConsentVerificationResult.Verified) return true;
                if (r is UserConsentVerificationResult.Canceled or UserConsentVerificationResult.RetriesExhausted) return false;
            }
        }
        catch (Exception e) { Log.W("sign-in: Windows Hello: " + e.Message); }
        return await Task.Run(() => Password(hwnd));
    }

    /// Windows' password box, for the signed-in account only
    static bool Password(IntPtr hwnd)
    {
        using var me = WindowsIdentity.GetCurrent();
        int error = 0;
        for (int i = 0; i < 3; i++)
        {
            var ui = new CREDUI_INFO { cbSize = Marshal.SizeOf<CREDUI_INFO>(), hwndParent = hwnd, pszCaptionText = "MyDock", pszMessageText = "Type your Windows password to open Customise." };
            uint package = 0;
            bool save = false;
            if (CredUIPromptForWindowsCredentials(ref ui, error, ref package, IntPtr.Zero, 0, out var buf, out var size, ref save, 0x200 /* the signed-in account */) != 0) return false;
            StringBuilder user = new(514), domain = new(338), pw = new(1024);
            try
            {
                int u = user.Capacity, d = domain.Capacity, p = pw.Capacity;
                if (!CredUnPackAuthenticationBuffer(1 /* unprotect */, buf, size, user, ref u, domain, ref d, pw, ref p)) { Log.W("sign-in: " + new Win32Exception().Message); return false; }
                string name = user.ToString(), dom = domain.ToString();
                if (dom.Length == 0 && name.IndexOf('\\') is int at and > 0) { dom = name[..at]; name = name[(at + 1)..]; }
                if (LogonUser(name, dom.Length == 0 ? null : dom, pw, 2 /* interactive */, 0, out var token))
                {
                    try { using var who = new WindowsIdentity(token); if (who.User == me.User) return true; }
                    finally { CloseHandle(token); }
                    error = 1326;
                }
                else
                {
                    error = Marshal.GetLastWin32Error();
                    // an account without a password: Windows says so (1327) only when that is right
                    if (error == 1327 && pw.Length == 0 && Same(dom, name, me)) return true;
                }
            }
            finally
            {
                for (int k = 0; k < pw.Length; k++) pw[k] = '\0';
                if (buf != IntPtr.Zero) { for (int k = 0; k < size; k++) Marshal.WriteByte(buf, k, 0); Marshal.FreeCoTaskMem(buf); }
            }
        }
        return false;
    }

    static bool Same(string domain, string name, WindowsIdentity me)
    {
        try { return (SecurityIdentifier)new NTAccount(domain.Length == 0 ? name : domain + "\\" + name).Translate(typeof(SecurityIdentifier)) == me.User; }
        catch { return false; }
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct CREDUI_INFO { public int cbSize; public IntPtr hwndParent; public string pszMessageText; public string pszCaptionText; public IntPtr hbmBanner; }
    [DllImport("credui", CharSet = CharSet.Unicode, EntryPoint = "CredUIPromptForWindowsCredentialsW")]
    static extern int CredUIPromptForWindowsCredentials(ref CREDUI_INFO info, int error, ref uint package, IntPtr inBuf, uint inSize, out IntPtr outBuf, out uint outSize, [MarshalAs(UnmanagedType.Bool)] ref bool save, uint flags);
    [DllImport("credui", CharSet = CharSet.Unicode, SetLastError = true, EntryPoint = "CredUnPackAuthenticationBufferW")]
    [return: MarshalAs(UnmanagedType.Bool)]
    static extern bool CredUnPackAuthenticationBuffer(uint flags, IntPtr buf, uint size, StringBuilder user, ref int userMax, StringBuilder domain, ref int domainMax, StringBuilder pw, ref int pwMax);
    [DllImport("advapi32", CharSet = CharSet.Unicode, SetLastError = true, EntryPoint = "LogonUserW")]
    [return: MarshalAs(UnmanagedType.Bool)]
    static extern bool LogonUser(string user, string? domain, StringBuilder pw, int type, int provider, out IntPtr token);
    [DllImport("kernel32")] static extern bool CloseHandle(IntPtr h);
}
