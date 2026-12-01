"""After Test-Phase1A.ps1: uv run --no-project --with pywinpty python tests/ConPtySmoke.py"""
from argparse import ArgumentParser
from pathlib import Path
from queue import Empty, Queue
from shutil import which
from statistics import median
from threading import Thread
from time import monotonic

from winpty import Backend, PtyProcess


def main():
    root = Path(__file__).resolve().parent.parent
    shell = which('pwsh.exe')
    if not shell:
        raise RuntimeError('pwsh.exe is required')
    parser = ArgumentParser()
    parser.add_argument('--carapace', type=Path, help='Optional trusted carapace.exe (1.8.5 tested); no install or download')
    args = parser.parse_args()
    bridge = ['-CarapacePath', str(args.carapace.resolve(strict=True))] if args.carapace else []
    # Only this child and its throwaway history file receive our fixed input.
    proc = PtyProcess.spawn([shell, '-NoLogo', '-NoProfile', '-NonInteractive', '-File',
                             str(root / 'tests/Test-Phase1A.ps1'), '-ConsoleChild', *bridge],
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
        before, pending = pending.split(marker, 1)
        return before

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
        expect('P4_ALIAS_READY')
        expect('\x1b[?2004h')
        proc.write('fd -NoEn')
        expect('NoEnumerate')  # Native alias parameter, not a candidate from fd.exe.
        proc.write('\t\r')
        expect('P4_ALIAS_DONE')
        expect('P4_VT_TEXT_READY')
        expect('\x1b[?2004h')
        proc.write('\x1b[int]$x\rbracket-tail\r')
        for kind, query, label in [('PATH', 'git --cfg=.\\sr', 'src'),
                                   ('QUOTED', "git --cfg='.\\two wo", 'two words.txt'),
                                   ('DISTINCT', 'git --dir .\\sr', 'plain-path-value'),
                                   ('DYNAMIC', 'git --repo dyn', 'dynamic-from-session'),
                                   ('CD_CHILD', r'cd .\par', 'parent folder'),
                                   ('SPEC_CHILD', r'git --cfg=.\par', 'parent folder')]:
            expect(f'P3_{kind}_READY')
            expect('\x1b[?2004h')
            proc.write(query)
            expect(label)
            if kind.endswith('_CHILD'):
                proc.write('\t')  # Confirm the only directory; wait for a real nested candidate.
                expect('leaf child')
                proc.write('\x1b[B\r\r')
            elif kind == 'DISTINCT':
                expect('src')  # Same raw text, but only this item adds the directory separator.
                proc.write('\x1b[B\x1b[C\r\r')
            else:
                proc.write('\x1b[B\r\r')
            expect('\x1b[?2004l')
        expect('P3_BUSY_READY')
        expect('\x1b[?2004h')
        proc.write('git re')
        expect('P3_BUSY_ENTERED')  # The host is already running the OLD revision's slow provider.
        proc.write('mote ge')
        expect('get-url')  # This subcommand belongs only to the NEW revision.
        proc.write('\x1b[B\r\r')
        expect('P3_BUSY_PASS')
        samples = []
        for i in range(11):  # Discard one warm-up; five trials per provider speed.
            expect(f'P3_READY_{i}_')
            proc.write('git sta')
            expect('status')
            proc.write('\x1b[B')  # A current fast row is usable without waiting for native.
            expect('phase3-native')
            proc.write('\r\r')
            expect('P3_SAMPLE:')
            samples.append(tuple(map(float, expect(':P3_END').split(','))))
        for label, rows in [('ordinary', samples[1:6]), ('slow (+180 ms)', samples[6:])]:
            compute, visible, native = map(median, zip(*rows))
            print(f'{label}, n=5 median ms: fast computation={compute:.3f}, first selectable grid write={visible:.3f}, native arrival={native:.3f}')
            if label.startswith('slow') and any(first >= last for _, first, last in rows):
                raise RuntimeError('No visible, selectable grid before slow native completion')
        if args.carapace:
            expect('P3_BRIDGE_READY')
            expect('\x1b[?2004h')
            proc.write('git sta')
            expect('status')  # Built-in static candidate.
            expect('stage (')  # Native carapace-only row; label has no embedded SGR markup.
            proc.write('\x1b[B\x1b[C\x1b[C\r\r')
            expect('P3_BRIDGE_PASS')
            print('PASS carapace: static + real native grid, plain label, exact trailing space and preserved exit code')
        expect('P1A_CONSOLE_PASS')
        exit_code = Queue()
        Thread(target=lambda: exit_code.put(proc.wait()), daemon=True).start()
        if exit_code.get(timeout=6) != 0:
            raise RuntimeError('Private pwsh did not exit successfully')
        print('PASS Windows ConPTY: Win32 keys + type-ahead + cancellation; VT bracketed paste + undo/redo + cooked tail + multiline recall; inline recall; both module hooks preserve cooked tail; spec path (including quotes), dynamic values and two-tier latency')
    finally:
        proc.close(force=True)


if __name__ == '__main__':
    main()
