"""After Test-Phase1A.ps1: uv run --no-project --with pywinpty python tests/ConPtySmoke.py"""
from argparse import ArgumentParser
from pathlib import Path
from queue import Empty, Queue
from shutil import which
from statistics import median
from tempfile import TemporaryDirectory
from threading import Thread
from time import monotonic, sleep

from winpty import Backend, PtyProcess


def resize_drag(shell, root, prompt):
    with TemporaryDirectory(prefix='psac-drag-') as tmp:
        ack = Path(tmp) / 'sample'
        # A full-width panel rule can temporarily reflow into 15 rows. Leave enough
        # height to distinguish overwritten host output from normal viewport scrolling.
        height = 48 if prompt == 'panel' else 30
        proc = PtyProcess.spawn([shell, '-NoLogo', '-NoProfile', '-NonInteractive', '-File',
                                 str(root / 'tests/Test-Phase1A.ps1'), '-ResizeDrag', str(ack), '-DragPrompt', prompt],
                                cwd=str(root), backend=Backend.ConPTY, dimensions=(height, 120))
        output = []
        def drain():
            try:
                while True:
                    output.append(proc.read(4096))
            except (EOFError, ConnectionError):
                pass
        Thread(target=drain, daemon=True).start()
        def wait(suffix):
            file = ack.with_name(ack.name + str(suffix)); end = monotonic() + 10
            while not file.exists():
                error = ack.with_name(ack.name + 'error')
                if error.exists(): raise RuntimeError(f'Drag checkpoint {suffix}: {error.read_text(encoding="utf-8")}')
                if not proc.isalive() or monotonic() > end:
                    raise RuntimeError(f'Drag checkpoint {suffix}: {"".join(output)[-1800:]!r}')
                sleep(.01)
        try:
            wait('ready'); proc.write('把光标移到草稿中间, 缩窄窗口再放宽' + '\x1b[D' * 7 + ('\x12' if prompt == 'panel' else '')); wait(1)
            for n, widths in enumerate(((76,57,40,32,24,19),(16,13,11,10,9,8),(),
                                        (9,12,17,25,36),(53,82,114)), 2):
                for w in widths:
                    proc.setwinsize(height,w)
                    if prompt == 'plain': sleep(.09)  # Steady drag across idle repaints; other cases coalesce bursts.
                if n == 4: proc.write('对照')
                wait(n)
            proc.write('\r'); wait('done')
            if proc.wait() != 0: raise RuntimeError(f'Drag submission: {"".join(output)[-1600:]!r}')
            print(f'PASS continuous passive ConPTY drag (prompt={prompt}): 8-column edit, exact prior output, one draft, caret and submission')
        finally:
            proc.close(force=True)


def main():
    root = Path(__file__).resolve().parent.parent
    shell = which('pwsh.exe')
    if not shell:
        raise RuntimeError('pwsh.exe is required')
    parser = ArgumentParser()
    parser.add_argument('--carapace', type=Path, help='Optional trusted carapace.exe (1.8.5 tested); no install or download')
    parser.add_argument('--resize-only', action='store_true', help='Run just the same-read drag regression')
    args = parser.parse_args()
    for prompt in ('plain', 'wide', 'lost', 'panel'):
        resize_drag(shell, root, prompt)
    if args.resize_only:
        return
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
            # Delete a flag backward, a toned hand forward, and the ZWJ family backward, between ASCII neighbors.
            back = '\x7f' if mode == 'VT' else '\x1b[8;14;8;1;0;1_\x1b[8;14;8;0;0;1_'
            proc.write('现在 module-👨‍👩‍👧‍👦👍🏽🇨🇳line🙂')
            expect('👨‍👩‍👧‍👦👍🏽🇨🇳line🙂')  # Actual terminal output while editing under CP936, not just the returned string.
            proc.write('\x1b[D' * 5 + back + '\x1b[D\x1b[3~' + back)
            expect('module-line🙂')
            proc.write('\x07tail\r')
            final = expect('P2_MODULE_DONE_' + mode)
            if 'module-line?' in final:
                raise RuntimeError(f'CP936 replaced emoji during final painting ({mode})')
        expect('P4_ALIAS_READY')
        expect('\x1b[?2004h')
        proc.write('fd -NoEn')
        expect('NoEnumerate')  # Native alias parameter, not a candidate from fd.exe.
        proc.write('\t\r')
        expect('P4_ALIAS_DONE')
        expect('P4_VT_TEXT_READY')
        expect('\x1b[?2004h')
        proc.write('\x1b[int]$x\rbracket-tail\r')
        for grow in (False, True):
            expect('P4_PROMPT_END')
            if grow:
                expect('\x1b[?2004h')
            proc.write('first _END\nsecondXY' if grow else 'draftXY')
            expect('secondXY' if grow else 'draftXY')
            proc.setwinsize(30 if grow else 16, 120 if grow else 32)
            proc.write('\x1b[D\x1b[DZ')  # Insert in the middle after the resize.
            expect('secondZ' if grow else 'draftZ')
            proc.write('\x16\r')  # Sample actual cells/caret, then check final drawing and returned text.
            expect(f'P4_RESIZE_DONE_{grow}')
        expect('UX_PROMPT>')
        expect('\x1b[?2004h')
        proc.write('echo inl')
        expect('ine-ghost-works')  # Inline history ghost text rendered to ConPTY.
        proc.write('\x0c\x1b[C\r')  # Ctrl+L clear screen, Right accepts ghost text, Enter submits.
        expect('P4_UX_DONE')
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
        print('PASS Windows ConPTY: Win32 keys + type-ahead + cancellation; VT bracketed paste + undo/redo + cooked tail + multiline recall; inline recall; both module hooks paint Unicode under CP936, delete whole graphemes and preserve cooked tail; shrink/grow preserve prompt, draft and caret; spec path (including quotes), dynamic values and two-tier latency')
    finally:
        proc.close(force=True)


if __name__ == '__main__':
    main()
