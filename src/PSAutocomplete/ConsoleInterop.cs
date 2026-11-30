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

    public ConsoleModeScope()
    {
        if (!OperatingSystem.IsWindows())
            return;

        _inHandle = GetStdHandle(StdInputHandle);
        _outHandle = GetStdHandle(StdOutputHandle);

        if (_inHandle != nint.Zero && GetConsoleMode(_inHandle, out _origInMode))
        {
            _hasInMode = true;
            uint rawIn = (_origInMode & ~(EnableProcessedInput | EnableLineInput | EnableEchoInput | EnableVirtualTerminalInput))
                         | EnableWindowInput;
            SetConsoleMode(_inHandle, rawIn);
        }

        if (_outHandle != nint.Zero && GetConsoleMode(_outHandle, out _origOutMode))
        {
            _hasOutMode = true;
            SetConsoleMode(_outHandle, _origOutMode | EnableVirtualTerminalProcessing);
        }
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

    public int DrainConsoleEvents(InputRecord[] buffer)
    {
        if (_repeatedBoundary is { } repeat)
        {
            _repeatedBoundary = null;
            buffer[0] = repeat;
            return 1;
        }

        if (!PeekConsoleInputW(_inHandle, buffer, (uint)buffer.Length, out uint peeked))
            throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error());
        int count = ReadablePrefix(buffer.AsSpan(0, (int)peeked));
        if (count == 0)
            return 0;
        if (!ReadConsoleInputW(_inHandle, buffer, (uint)count, out uint read))
            throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error());
        return (int)read;
    }

    internal static int ReadablePrefix(ReadOnlySpan<InputRecord> records)
    {
        for (int i = 0; i < records.Length; i++)
            if (records[i].EventType == KeyEventType && records[i].KeyEvent.MayEndLine)
                return i + 1;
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

        if (_hasInMode)
            SetConsoleMode(_inHandle, _origInMode);
        if (_hasOutMode)
            SetConsoleMode(_outHandle, _origOutMode);
    }
}
