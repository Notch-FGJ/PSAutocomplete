"""After Test-Phase1A.ps1: uv run --no-project --with pywinpty python tests/ConPtySmoke.py"""
from pathlib import Path
from queue import Empty, Queue
from shutil import which
from threading import Thread
from time import monotonic

from winpty import Backend, PtyProcess


def main():
    root = Path(__file__).resolve().parent.parent
    shell = which('pwsh.exe')
    if not shell:
        raise RuntimeError('pwsh.exe is required')
    # Only this child and its throwaway history file receive our fixed input.
    proc = PtyProcess.spawn([shell, '-NoLogo', '-NoProfile', '-NonInteractive', '-File',
                             str(root / 'tests/Test-Phase1A.ps1'), '-ConsoleChild'],
                            cwd=str(root), backend=Backend.ConPTY, dimensions=(30, 120))
    chunks = Queue()

    def drain():
        try:
            while True:
                data = proc.read(4096)
                if data:
                    chunks.put(data)
        except (EOFError, ConnectionAbortedError, ConnectionResetError):
            pass
        finally:
            chunks.put(None)

    Thread(target=drain, daemon=True).start()
    pending = ''

    def expect(marker):
        nonlocal pending
        deadline = monotonic() + 12
        while marker not in pending:
            try:
                part = chunks.get(timeout=max(0, deadline - monotonic()))
            except Empty:
                raise RuntimeError(f'Timeout waiting for {marker}: {pending[-1200:]!r}') from None
            if part is None:
                raise RuntimeError(f'Console exited before {marker}: {pending[-1200:]!r}')
            pending += part
        pending = pending.split(marker, 1)[1]

    try:
        expect('P1A_FIRST_READY')
        proc.write('中中😀\rtwo\r')  # One write. The second line belongs to Console.ReadLine, not our editor.
        expect('P1A_SECOND_READY')
        proc.write('dotnet phase1a')
        expect('P1A_PROVIDER_ENTERED')
        proc.write('\x03ok\r')  # Ctrl+C and type-ahead for the next prompt, also in one write.
        expect('P1A_THIRD_READY')
        expect('P1B_WIN_READY')
        proc.write('one two\x08😀\x1b[13;28;13;1;16;1_\x1b[13;28;13;0;16;1_\x16\r')
        expect('P1B_VT_READY')
        expect('\x1b[?2004h')  # Wait until this reader actually owns VT input.
        proc.write('\x1b[200~Write-Output first # comment\r\nWrite-Output second\x1b[201~')
        proc.write('\x1a\x19\rhost-tail\r')  # Undo/redo paste, then submit; cooked host owns tail.
        expect('\x1b[?2004l')
        expect('P1B_RECALL_READY')
        expect('\x1b[?2004h')
        proc.write('Write-Out\x12put\x1b[B\r\r')  # Filter, select, confirm, submit.
        for mode in ('False', 'True'):
            expect('P1B_ARROW_' + mode)
            if mode == 'True':
                expect('\x1b[?2004h')
            proc.write('no-hit\x12\x15\x1b[A\x1b[A\x1b[B\r')  # Clear search; older/older/newer; single Enter.
        for mode in ('Win32', 'VT'):
            expect('P2_MODULE_READY_' + mode)
            if mode == 'VT':
                expect('\x1b[?2004h')
            proc.write('module-line\x07tail\r')  # Remapped Ctrl+G submits without eating Console.ReadLine's tail.
            expect('P2_MODULE_DONE_' + mode)
        expect('P1A_CONSOLE_PASS')
        exit_code = Queue()
        Thread(target=lambda: exit_code.put(proc.wait()), daemon=True).start()
        if exit_code.get(timeout=6) != 0:
            raise RuntimeError('Private pwsh did not exit successfully')
        print('PASS Windows ConPTY: Win32 keys + type-ahead + cancellation; VT bracketed paste + undo/redo + cooked tail + multiline recall; inline recall; both module hooks submit on a remapped key and preserve cooked tail')
    finally:
        proc.close(force=True)


if __name__ == '__main__':
    main()
