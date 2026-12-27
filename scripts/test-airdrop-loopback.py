#!/usr/bin/env python3
# SPDX-License-Identifier: GPL-2.0-only
"""End-to-end check of nekodrop-airdrop.exe without a radio or an iPhone.

Starts two engines in --loopback mode on ::1. One receives and the
other finds it as a fixed peer, sends a small file, a 3 MB file with a
non-ASCII name and a FileIcon preview, then a link. Every file must arrive with
the same SHA-256. A same-name replacement must receive neither files nor links.
Needs IPv6 loopback (any Windows install has it).
With --confirm, decline one offer and explicitly approve each expected transfer.

    python scripts/test-airdrop-loopback.py [path\\to\\nekodrop-airdrop.exe]
    python scripts/test-airdrop-loopback.py path\\to\\nekodrop-engine.exe --confirm
"""
import argparse
import hashlib
import json
import os
import queue
import shutil
import subprocess
import sys
import tempfile
import threading
import time
import base64
from pathlib import Path

REPO = Path(__file__).resolve().parent.parent
PORT = 18771
TIMEOUT = 60


def find_exe(path):
    if path is not None:
        return path.resolve(strict=True)
    for c in ('rust/target/release/nekodrop-airdrop.exe', 'rust/target/release/nekodrop-airdrop',
              'build/stage/nekodrop-airdrop.exe', 'rust/target/release/nekodrop-engine.exe',
              'rust/target/release/nekodrop-engine', 'build/stage/nekodrop-engine.exe'):
        if (REPO / c).exists():
            return REPO / c
    sys.exit('nekodrop-airdrop not found: build it with cargo build --release -p nekodrop-airdrop')


class Engine:
    def __init__(self, exe, role, args, work):
        self.role = role
        self.events = queue.Queue()
        self.log = work / f'{role}.log'
        env = os.environ.copy()
        env.pop('NEKODROP_IDENTITY', None)  # Each fixture must use its own temporary identity.
        applet = ['airdrop'] if exe.stem.lower() == 'nekodrop-engine' else []
        self.proc = subprocess.Popen([str(exe), *applet, *args], stdin=subprocess.PIPE, stdout=subprocess.PIPE,
                                     stderr=open(self.log, 'wb'), cwd=work, env=env)
        threading.Thread(target=self._read, daemon=True).start()

    def _read(self):
        for raw in self.proc.stdout:
            line = raw.decode('utf-8', 'replace').strip()
            if not line:
                continue
            try:
                self.events.put(json.loads(line))
            except ValueError:
                print(f'  [{self.role}] not JSON: {line}')

    def do(self, **command):
        self.proc.stdin.write((json.dumps(command, ensure_ascii=False) + '\n').encode('utf-8'))
        self.proc.stdin.flush()

    def wait(self, want, what):
        deadline = time.monotonic() + TIMEOUT
        while time.monotonic() < deadline:
            try:
                e = self.events.get(timeout=0.5)
            except queue.Empty:
                if self.proc.poll() is not None:
                    raise SystemExit(f'{self.role} exited ({self.proc.returncode}) waiting for {what}; see {self.log}')
                continue
            if e.get('event') in ('fatal', 'error'):
                raise SystemExit(f'{self.role}: {e}')
            if want(e):
                return e
            if e.get('event') == 'send' and e.get('state') in ('failed', 'declined', 'cancelled'):
                raise SystemExit(f'{self.role}: send ended: {e}')
        raise SystemExit(f'{self.role}: no {what} within {TIMEOUT} s; see {self.log}')

    def stop(self):
        try:
            self.do(do='quit')
            self.proc.wait(10)
        except Exception:
            self.proc.kill()

    def answer(self, asked, *, accept, files=(), urls=()):
        if (asked.get('waits') is not True or not asked.get('id')
                or [f['name'] for f in asked['files']] != [p.name for p in files]
                or asked['urls'] != list(urls)):
            raise SystemExit(f'Expected a pending offer for the selected payload: {asked}')
        self.do(do='answer', id=asked['id'], accept=accept)
        reply = self.wait(lambda e: e.get('event') == 'answered' and e.get('id') == asked['id'],
                          'confirmation response')
        if reply.get('how') != ('accepted' if accept else 'declined'):
            raise SystemExit(f'Wrong receiver decision: {reply}')


def sha(path):
    return hashlib.sha256(Path(path).read_bytes()).hexdigest()


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('exe', nargs='?', type=Path)
    parser.add_argument('--confirm', action='store_true', default='NEKODROP_MT7921_ONLY' in os.environ,
                        help='Exercise per-transfer confirmation and refusal without --take-all')
    args = parser.parse_args()
    exe = find_exe(args.exe)
    receive_flags = [] if args.confirm else ['--take-all']
    work = Path(tempfile.mkdtemp(prefix='nekodrop-airdrop-loopback-'))
    inbox, outbox = work / 'inbox', work / 'outbox'
    inbox.mkdir()
    outbox.mkdir()
    small = outbox / 'hello.txt'
    small.write_text('nekodrop loopback\n', encoding='utf-8')
    big = outbox / '猫 测试 file.bin'
    big.write_bytes(os.urandom(3 * 1024 * 1024))
    icon = base64.b64encode(b'\xff\xd8\xff\xe0' + os.urandom(2000)).decode()

    receiver = Engine(exe, 'receiver', ['--loopback', *receive_flags, '--name', 'Loopback Receiver',
                                        '--port', str(PORT), '--outdir', str(inbox), '--keys', str(work / 'keys-r')], work)
    sender = None
    ok = False
    try:
        ready = receiver.wait(lambda e: e.get('event') == 'ready', 'ready')
        if ready.get('ask') is not args.confirm:
            raise SystemExit(f'Unexpected confirmation mode: {ready}')
        receiver.wait(lambda e: e.get('event') == 'receiving' and e.get('on'), 'receiving on')
        print(f'receiver listening on [::1]:{PORT}')
        sender = Engine(exe, 'sender', ['--loopback', '--name', 'Loopback Sender', '--port', str(PORT + 1),
                                        '--peer', f'[::1]:{PORT}', '--outdir', str(outbox), '--keys', str(work / 'keys-s')], work)
        sender.wait(lambda e: e.get('event') == 'ready', 'ready')
        sender.do(do='look', on=True)
        peer = sender.wait(lambda e: e.get('event') == 'peer', 'peer')
        print(f'sender found {peer.get("name")!r} ({peer["id"]})')
        if peer.get('name') != 'Loopback Receiver':
            raise SystemExit(f'unexpected receiver name: {peer}')

        target = peer['targetId']
        if not target or target == peer['id']:
            raise SystemExit('expected a separate discovery handle')

        if args.confirm:
            sender.do(do='send', id='t0', peer=target, files=[str(small)])
            asked = receiver.wait(lambda e: e.get('event') == 'asked', 'offer to decline')
            receiver.answer(asked, accept=False, files=[small])
            sender.wait(lambda e: e.get('event') == 'send' and e.get('id') == 't0'
                        and e.get('state') == 'declined', 'sender notified of refusal')
            if any(inbox.iterdir()):
                raise SystemExit('Declined transfer left a file in the inbox')
            print('declined offer left inbox empty')

        for n, (files, extra) in enumerate([([small], {}), ([big], {'icon': icon})], 1):
            sender.do(do='send', id=f't{n}', peer=peer['id'] if n == 1 else target, files=[str(f) for f in files], **extra)
            if args.confirm:
                asked = receiver.wait(lambda e: e.get('event') == 'asked', f'file offer t{n}')
                receiver.answer(asked, accept=True, files=files)
            expected = sum(f.stat().st_size for f in files)
            previous = 0
            while True:
                event = sender.wait(lambda e, n=n: e.get('event') == 'send' and e.get('id') == f't{n}',
                                    f'send t{n} progress')
                state = event.get('state')
                if state in ('failed', 'declined', 'cancelled'):
                    raise SystemExit(f'send t{n} ended: {event}')
                if state not in ('sending', 'finishing', 'sent'):
                    continue
                done = event['done']
                if event['total'] != expected or not previous <= done <= expected:
                    raise SystemExit(f'send t{n} expected {expected} file bytes, got {event}')
                previous = done
                if state == 'sent':
                    if done != expected:
                        raise SystemExit(f'send t{n} incomplete: {done}/{expected}')
                    break
            stored = receiver.wait(lambda e: e.get('event') == 'stored', 'stored')
            if len(stored['names']) != len(files) or (args.confirm and stored['id'] != asked['id']):
                raise SystemExit(f'Wrong stored file count or transfer id: {stored}')
            folder = Path(stored['folder'])
            for f, name in zip(files, stored['names']):
                got = folder / name
                if not got.is_file() or sha(got) != sha(f):
                    raise SystemExit(f'{f.name}: stored {got} does not match')
            print(f'send t{n}: {", ".join(stored["names"])} arrived intact')

        urls = ['https://example.com/nekodrop']
        sender.do(do='send', id='t3', peer=target, urls=urls)
        if args.confirm:
            asked = receiver.wait(lambda e: e.get('event') == 'asked', 'link offer')
            receiver.answer(asked, accept=True, urls=urls)
            receiver.wait(lambda e: e.get('event') == 'stored' and e.get('id') == asked['id'], 'link stored')
        sender.wait(lambda e: e.get('event') == 'send' and e.get('id') == 't3' and e.get('state') == 'sent', 'link sent')
        print('link sent')
        # Keep the sender and its discovery result. Replace the receiver at
        # the same endpoint with a namesake that has a different TLS identity.
        receiver.stop()
        receiver = Engine(exe, 'replacement', ['--loopback', *receive_flags, '--name', 'Loopback Receiver',
                                                '--port', str(PORT), '--outdir', str(inbox),
                                                '--keys', str(work / 'keys-other')], work)
        ready = receiver.wait(lambda e: e.get('event') == 'receiving' and e.get('on'), 'replacement')
        if ready.get('port') != PORT:
            raise SystemExit('replacement did not bind the original port')
        for tx, destination, payload in [('t4', target, {'files': [str(small)], 'icon': icon}),
                                         ('t5', peer['id'], {'urls': ['https://example.com/changed']})]:
            sender.do(do='send', id=tx, peer=destination, **payload)
            # t4 refuses with receiver_changed and invalidates the cached certificate.
            # The follow-up send on the older discovery handle is then legitimately gone;
            # both mean the same-name replacement was refused before /Ask.
            reasons = ('receiver_changed', 'gone') if tx == 't5' else ('receiver_changed',)
            sender.wait(lambda e, tx=tx, reasons=reasons: e.get('event') == 'send' and e.get('id') == tx
                        and e.get('state') == 'failed' and e.get('reason') in reasons,
                        f'{tx} refused before /Ask')
        print('same-name replacement refused for files and links')

        sender.do(do='look', on=False)
        sender.wait(lambda e: e.get('event') == 'looking' and not e['on'], 'search stopped')
        sender.do(do='look', on=True)
        fresh = sender.wait(lambda e: e.get('event') == 'peer', 'replacement peer')
        if fresh['id'] != peer['id'] or fresh['targetId'] == target:
            raise SystemExit('rediscovery must replace the handle even at the same address')
        sender.do(do='send', id='t6', peer=target, files=[str(small)])
        sender.wait(lambda e: e.get('event') == 'send' and e.get('id') == 't6'
                    and e.get('state') == 'failed' and e.get('reason') == 'gone', 'expired handle rejected')
        print('expired selection refused after rediscovery')

        # A fresh, explicit selection works. Its request must be the first
        # one the replacement sees, with no stale URL, preview or filename.
        sender.do(do='send', id='t7', peer=fresh['targetId'], files=[str(big)])
        asked = receiver.wait(lambda e: e.get('event') == 'asked', 'first request on replacement')
        if [f['name'] for f in asked['files']] != [big.name] or asked.get('links') or asked.get('icon'):
            raise SystemExit('replacement received an unexpected request')
        if args.confirm:
            receiver.answer(asked, accept=True, files=[big])
        sender.wait(lambda e: e.get('event') == 'send' and e.get('id') == 't7' and e.get('state') == 'sent',
                    'new selection sent')
        stored = receiver.wait(lambda e: e.get('event') == 'stored' and e.get('id') == asked['id'],
                               'replacement stored the new selection')
        if len(stored['names']) != 1 or sha(Path(stored['folder']) / stored['names'][0]) != sha(big):
            raise SystemExit('Replacement did not receive the approved file intact')
        print('fresh selection reached the replacement')
        ok = True
    finally:
        for e in (sender, receiver):
            if e:
                e.stop()
        if ok:
            shutil.rmtree(work, ignore_errors=True)
        else:
            print(f'logs kept in {work}')
    print('loopback AirDrop OK')


if __name__ == '__main__':
    for stream in (sys.stdout, sys.stderr):
        if hasattr(stream, 'reconfigure'):
            stream.reconfigure(encoding='utf-8', errors='replace')
    main()
