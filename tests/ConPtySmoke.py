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
        expect('P1A_CONSOLE_PASS')
        exit_code = Queue()
        Thread(target=lambda: exit_code.put(proc.wait()), daemon=True).start()
        if exit_code.get(timeout=6) != 0:
            raise RuntimeError('Private pwsh did not exit successfully')
        print('PASS real Windows ConPTY: Unicode, OS type-ahead, Ctrl+C during native completion, next prompt, history')
    finally:
        proc.close(force=True)


if __name__ == '__main__':
    main()
