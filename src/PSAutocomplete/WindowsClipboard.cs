using System.Runtime.InteropServices;

namespace PSAutocomplete;

internal interface ITextClipboard
{
    string? Read();
    bool Write(string text);
}

// Win32 Unicode text only. Called on a user shortcut, never during completion or rendering.
internal sealed class WindowsClipboard : ITextClipboard
{
    public static readonly WindowsClipboard Instance = new();
    private const uint UnicodeText = 13;
    [DllImport("user32")] private static extern bool OpenClipboard(nint owner);
    [DllImport("user32")] private static extern bool CloseClipboard();
    [DllImport("user32")] private static extern bool EmptyClipboard();
    [DllImport("user32")] private static extern nint GetClipboardData(uint format);
    [DllImport("user32")] private static extern nint SetClipboardData(uint format, nint data);
    [DllImport("kernel32")] private static extern nint GetConsoleWindow();
    [DllImport("kernel32")] private static extern nint GlobalAlloc(uint flags, nuint bytes);
    [DllImport("kernel32")] private static extern nint GlobalLock(nint memory);
    [DllImport("kernel32")] private static extern bool GlobalUnlock(nint memory);
    [DllImport("kernel32")] private static extern nint GlobalFree(nint memory);
    [DllImport("kernel32")] private static extern nuint GlobalSize(nint memory);

    public string? Read()
    {
        if (!OpenClipboard(GetConsoleWindow())) return null;
        try
        {
            nint data = GetClipboardData(UnicodeText);
            if (data == 0) return null;
            nuint chars = GlobalSize(data) / 2;
            if (chars == 0 || chars > int.MaxValue) return null;
            nint p = GlobalLock(data);
            if (p == 0) return null;
            try
            {
                string s = Marshal.PtrToStringUni(p, (int)chars);
                int nul = s.IndexOf('\0');
                return nul < 0 ? s : s[..nul];
            }
            finally { GlobalUnlock(data); }
        }
        finally { CloseClipboard(); }
    }

    public bool Write(string text)
    {
        nint owner = GetConsoleWindow();
        if (owner == 0) return false;
        char[] chars = (LineBuffer.NormalizeNewlines(text).Replace("\n", "\r\n") + '\0').ToCharArray();
        nint data = GlobalAlloc(2 /* GMEM_MOVEABLE */, (nuint)chars.Length * 2);
        if (data == 0) return false;
        try
        {
            nint p = GlobalLock(data);
            if (p == 0) return false;
            try { Marshal.Copy(chars, 0, p, chars.Length); }
            finally { GlobalUnlock(data); }
            if (!OpenClipboard(owner)) return false;
            try
            {
                if (!EmptyClipboard() || SetClipboardData(UnicodeText, data) == 0) return false;
                data = 0; // Windows now owns the HGLOBAL.
                return true;
            }
            finally { CloseClipboard(); }
        }
        finally { if (data != 0) GlobalFree(data); }
    }
}
