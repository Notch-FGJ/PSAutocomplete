using System.Runtime.InteropServices;

namespace PSAutocomplete;

[StructLayout(LayoutKind.Explicit)]
internal struct InputRecord
{
    [FieldOffset(0)] public ushort EventType;
    [FieldOffset(4)] public KeyEventRecord KeyEvent;
    [FieldOffset(4)] public WindowBufferSizeRecord WindowBufferSizeEvent;
}

[StructLayout(LayoutKind.Explicit, CharSet = CharSet.Unicode)]
internal struct KeyEventRecord
{
    [FieldOffset(0)] public int bKeyDown;
    [FieldOffset(4)] public ushort wRepeatCount;
    [FieldOffset(6)] public ushort wVirtualKeyCode;
    [FieldOffset(8)] public ushort wVirtualScanCode;
    [FieldOffset(10)] public char UnicodeChar;
    [FieldOffset(12)] public uint dwControlKeyState;

    public readonly bool Ctrl => (dwControlKeyState & (ConsoleModeScope.LeftCtrlPressed | ConsoleModeScope.RightCtrlPressed)) != 0;
    public readonly bool Shift => (dwControlKeyState & ConsoleModeScope.ShiftPressed) != 0;
    public readonly bool Alt => (dwControlKeyState & (ConsoleModeScope.LeftAltPressed | ConsoleModeScope.RightAltPressed)) != 0;
    public readonly bool IsCtrl(char letter) => Ctrl && !Alt && (wVirtualKeyCode == letter || UnicodeChar == letter - '@');
    public readonly bool MayEndLine => bKeyDown != 0 && (wVirtualKeyCode == 0x0D || IsCtrl('C') || IsCtrl('D'));
}

[StructLayout(LayoutKind.Sequential)]
internal struct WindowBufferSizeRecord
{
    public short X;
    public short Y;
}

internal sealed class ConsoleModeScope : IDisposable
{
    private const int StdInputHandle = -10;
    private const int StdOutputHandle = -11;

    private const uint EnableProcessedInput = 0x0001;
    private const uint EnableLineInput = 0x0002;
    private const uint EnableEchoInput = 0x0004;
    private const uint EnableWindowInput = 0x0008;
    private const uint EnableVirtualTerminalInput = 0x0200;
    private const uint EnableVirtualTerminalProcessing = 0x0004;

    public const ushort KeyEventType = 0x0001;
    public const ushort WindowBufferSizeEventType = 0x0004;

    public const uint RightAltPressed = 0x0001;
    public const uint LeftAltPressed = 0x0002;
    public const uint RightCtrlPressed = 0x0004;
    public const uint LeftCtrlPressed = 0x0008;
    public const uint ShiftPressed = 0x0010;

    private readonly nint _inHandle;
    private readonly nint _outHandle;
    private readonly uint _origInMode;
    private readonly uint _origOutMode;
    private readonly bool _hasInMode;
    private readonly bool _hasOutMode;
    private bool _disposed;

    // A single INPUT_RECORD may encode several Enters. Only its unused repeats
    // are carried between readers; subsequent records stay in the OS queue.
    private static InputRecord? _repeatedBoundary;

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern nint GetStdHandle(int nStdHandle);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetConsoleMode(nint hConsoleHandle, out uint lpMode);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetConsoleMode(nint hConsoleHandle, uint dwMode);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool PeekConsoleInputW(nint hConsoleInput, [Out] InputRecord[] buffer, uint length, out uint read);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool ReadConsoleInputW(
        nint hConsoleInput,
        [Out] InputRecord[] lpBuffer,
        uint nLength,
        out uint lpNumberOfEventsRead);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern uint WaitForMultipleObjects(
        uint nCount,
        nint[] lpHandles,
        bool bWaitAll,
        uint dwMilliseconds);

    private bool _bracketed;
    public ConsoleModeScope() : this(false) { }

    public ConsoleModeScope(bool vtInput)
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException("Windows console required");
        _inHandle = GetStdHandle(StdInputHandle);
        _outHandle = GetStdHandle(StdOutputHandle);
        try
        {
            if (_inHandle != 0 && GetConsoleMode(_inHandle, out _origInMode))
            {
                _hasInMode = true;
                uint raw = (_origInMode & ~(EnableProcessedInput | EnableLineInput | EnableEchoInput | EnableVirtualTerminalInput)) | EnableWindowInput;
                if (!SetConsoleMode(_inHandle, vtInput ? raw | EnableVirtualTerminalInput : raw))
                    throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error());
            }
            if (_outHandle != 0 && GetConsoleMode(_outHandle, out _origOutMode))
            {
                _hasOutMode = true;
                // Delay autowrap; drawing uses explicit row positions and CRLF.
                if (!SetConsoleMode(_outHandle, _origOutMode | EnableVirtualTerminalProcessing | 0x0008) &&
                    !SetConsoleMode(_outHandle, _origOutMode | EnableVirtualTerminalProcessing))
                    throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error());
            }
            if (vtInput)
            {
                if (!_hasInMode || !_hasOutMode) throw new InvalidOperationException("VT paste requires an interactive console");
                _bracketed = true;
                Console.Write("\x1b[?2004h");
            }
        }
        catch { Dispose(); throw; }
    }

    public int WaitForInputOrWake(nint wakeEventHandle, uint timeoutMs = 100)
    {
        if (_repeatedBoundary.HasValue)
            return 0;
        nint[] handles = [_inHandle, wakeEventHandle];
        uint res = WaitForMultipleObjects(2, handles, false, timeoutMs);
        return res switch
        {
            0 => 0,      // Console input ready
            1 => 1,      // UI wake event signaled
            0xFFFFFFFF => throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error()),
            _ => -1,     // Timeout
        };
    }

    public int DrainConsoleEvents(InputRecord[] buffer, int limit = int.MaxValue)
    {
        if (_repeatedBoundary is { } repeat)
        {
            _repeatedBoundary = null;
            buffer[0] = repeat;
            return 1;
        }

        if (!PeekConsoleInputW(_inHandle, buffer, (uint)Math.Min(limit, buffer.Length), out uint peeked))
            throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error());
        int count = ReadablePrefix(buffer.AsSpan(0, (int)peeked), _bracketed);
        if (count == 0)
            return 0;
        if (!ReadConsoleInputW(_inHandle, buffer, (uint)count, out uint read))
            throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error());
        return (int)read;
    }

    internal static int ReadablePrefix(ReadOnlySpan<InputRecord> records, bool vt = false)
    {
        for (int i = 0; i < records.Length; i++)
        {
            var key = records[i].KeyEvent;
            if (records[i].EventType != KeyEventType || key.bKeyDown == 0) continue;
            // Include the last unit of *any* supported VT report that might submit/cancel.
            // A false positive just shortens this batch; a false negative eats type-ahead.
            if (key.MayEndLine || (vt && key.UnicodeChar is '\r' or '\x03' or '\x04' or 'u' or '~' or 'M')) return i + 1;
        }
        return records.Length;
    }

    internal static void CarryBoundaryRepeat(InputRecord record, ushort remaining)
    {
        record.KeyEvent.wRepeatCount = remaining;
        _repeatedBoundary = record;
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;

        try { if (_bracketed) Console.Write("\x1b[?2004l"); }
        finally
        {
            if (_hasInMode) SetConsoleMode(_inHandle, _origInMode);
            if (_hasOutMode) SetConsoleMode(_outHandle, _origOutMode);
        }
    }
}
