#!/usr/bin/env python3
"""fixed_timers.py (2026-11-30, David: "you shouldn't use fixed timers anywhere if possible").

Finds every fixed-literal timer in Galatea's client code (text client, MCP connector, helper scripts) and checks it against
textclient/fixed-timers-allowlist.tsv, where every remaining one is listed with its class and the reason it is still fixed.

  fixed_timers.py check            exit 1 if a fixed timer is not on the allow-list (or the list names more than the code has)
  fixed_timers.py list [--json]    every fixed timer: file, line, call
  fixed_timers.py counts           allow-list totals per class

Every allow-listed timer must also carry random variance (David, 2026-11-30: "if a fixed timer is truly unavoidable, build random
variance (jitter) into it; never use an exact constant interval"): C# wraps its value in Jitter.Of(..) (textclient/galatay-text/Jitter.cs),
shell scripts use sleep "$(jitter N)" / timeout "$(jitter N)", Python uses time.sleep(jitter(N)). The check fails on an unjittered one.

A new wait should use SimPace.Until(cond, nominalMs) (ends on the state itself) or SimPace.Settle(nominalMs) (stretches with
the measured server speed); see textclient/galatay-text/SimPace.cs. Only a wait that really must stay fixed (SL protocol or
rate limit, David's own duration, deliberate human pacing, a poll tick inside a loop that ends on its state, a safety deadline
on an awaited answer, a self-test) goes on the allow-list, with its reason.
Allow-list columns (tab separated): file, call (whitespace removed), count, class, reason. A call may have several rows
(one per class); their counts add up.
"""
import os, re, sys, json
from collections import Counter

ROOT = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
ALLOW = os.path.join(ROOT, 'textclient', 'fixed-timers-allowlist.tsv')
CLASSES = {
    'keep-poll': 'poll tick of a loop that ends on the state it checks (the tick is granularity, not the wait)',
    'keep-deadline': 'safety deadline on an awaited answer or lock (ends early when the answer comes)',
    'keep-human': 'deliberate human-facing pacing (speech, typing, gestures, pauses)',
    'keep-david': "David's own stated duration",
    'keep-protocol': 'SL protocol limit, rate limit or throttle',
    'keep-selftest': 'offline self-test timing',
    'keep-process': 'local process / supervisor timing, not the SL server',
    'keep-report': 'when a log-only report or diagnostic is written; nothing waits on it',
    'todo-a': 'not yet converted: should wait for the actual event/state',
    'todo-b': 'not yet converted: should stretch with measured server speed',
}
CS_DIRS = ['textclient/galatay-text', 'textclient/galatay-mcp']
SCRIPT_DIRS = ['textclient', 'scripts', 'textclient/galatay-voice']
CS_CALL = re.compile(r'Task\.Delay\(|Thread\.Sleep\(|\.CancelAfter\(|new CancellationTokenSource\(|\.WaitAsync\(|\.Wait\(')
JIT = re.compile(r'(?:GalatayText\.)?Jitter\.Of\(((?:[^()]|\((?:[^()]|\([^()]*\))*\))*)\)')
MEASURED = re.compile(r'(SimPace\.\w+|LoginPace\.Scaled)\((?:[^()]|\([^()]*\))*\)')
NUM = re.compile(r'(?<![\w.])\d[\d_]*(\.\d+)?(?![\w])')
SH_SLEEP = re.compile(r'(?<![\w.-])((?:sleep|timeout)\s+(?:(?P<j1>"?\$\(jitter\s+)[\d.]+\)"?|[\d.]+[smh]?(?=[\s;)]|$))'
                      r'|time\.sleep\(\s*(?:(?P<j2>jitter\(\s*)[\d.]+\s*\)|[\d.]+)\s*\))')


def _key(call):
    """The allow-list key: whitespace removed and any jitter wrapper taken off, so jittering a timer keeps its row."""
    k = re.sub(r'\s+', '', call)
    for _ in range(3):
        k2 = re.sub(r'(?:GalatayText\.)?Jitter\.Of\(((?:[^()]|\((?:[^()]|\([^()]*\))*\))*)\)', r'\1', k)
        k2 = re.sub(r'"?\$\(jitter([\d.]+)\)"?', r'\1', k2)
        k2 = re.sub(r'jitter\(([\d.]+)\)', r'\1', k2)
        if k2 == k:
            break
        k = k2
    return k


def _args(line, start):
    depth = 0
    for j in range(start, len(line)):
        c = line[j]
        if c == '(':
            depth += 1
        elif c == ')':
            depth -= 1
            if depth == 0:
                return line[start:j + 1]
    return line[start:]


def _strip_strings(l):
    return re.sub(r'\$?@?"(?:[^"\\]|\\.)*"', '""', l)


def scan(root=ROOT):
    hits = []
    for d in CS_DIRS:
        base = os.path.join(root, d)
        if not os.path.isdir(base):
            continue
        for f in sorted(os.listdir(base)):
            if not f.endswith('.cs'):
                continue
            rel = f'{d}/{f}'
            for i, raw in enumerate(open(os.path.join(base, f), encoding='utf-8', errors='replace'), 1):
                l = _strip_strings(raw.rstrip('\n'))
                code = l.split('//')[0]
                for m in CS_CALL.finditer(code):
                    call = _args(code, m.start())
                    inner = call[call.index('(') + 1:-1] if call.endswith(')') else call[call.index('(') + 1:]
                    inner = MEASURED.sub('', inner)   # SimPace.Ms(45000) / LoginPace.Scaled(..): measured, not fixed
                    nums = [n.group(0) for n in NUM.finditer(inner)]
                    if not nums:
                        continue
                    jittered = not any(NUM.finditer(JIT.sub('', inner)))   # every literal sits inside Jitter.Of(..)
                    if m.group(0) in ('.WaitAsync(', '.Wait(') and all(float(n.replace('_', '')) == 0 for n in nums):
                        continue   # WaitAsync(0): a try-lock, not a wait
                    hits.append(dict(file=rel, line=i, call=_key(call), jittered=jittered))
    seen = set()
    for d in SCRIPT_DIRS:
        base = os.path.join(root, d)
        if not os.path.isdir(base):
            continue
        for f in sorted(os.listdir(base)):
            if not (f.endswith('.sh') or f.endswith('.py')) or f.startswith('test_') or f == 'fixed_timers.py':
                continue
            rel = f'{d}/{f}'
            if rel in seen:
                continue
            seen.add(rel)
            for i, raw in enumerate(open(os.path.join(base, f), encoding='utf-8', errors='replace'), 1):
                l = raw.strip()
                if l.startswith('#'):
                    continue
                for m in SH_SLEEP.finditer(l.split(' #')[0]):
                    j = bool(m.group('j1') or m.group('j2'))
                    hits.append(dict(file=rel, line=i, call=_key(m.group(0)), jittered=j))
    return hits


def load_allow(path=ALLOW):
    rows = {}
    if not os.path.exists(path):
        return rows
    for n, line in enumerate(open(path, encoding='utf-8'), 1):
        if not line.strip() or line.startswith('#'):
            continue
        p = line.rstrip('\n').split('\t')
        if len(p) != 5:
            raise SystemExit(f'{path}:{n}: need 5 tab-separated columns (file, call, count, class, reason)')
        f, call, cnt, cls, why = p
        if cls not in CLASSES:
            raise SystemExit(f'{path}:{n}: unknown class {cls!r} (one of {", ".join(CLASSES)})')
        if not why.strip():
            raise SystemExit(f'{path}:{n}: a reason is required')
        rows.setdefault((f, call), []).append((int(cnt), cls, why))
    return {k: (sum(r[0] for r in v), v) for k, v in rows.items()}


def check(root=ROOT, allow_path=ALLOW):
    """Returns a list of problems (empty = ok)."""
    hits = scan(root)
    allow = load_allow(allow_path)
    have = Counter((h['file'], h['call']) for h in hits)
    probs = []
    for k, n in sorted(have.items()):
        a = allow.get(k, (0,))[0]
        if n > a:
            lines = [str(h['line']) for h in hits if (h['file'], h['call']) == k]
            probs.append(f'NEW fixed timer {k[1]} in {k[0]} (line {", ".join(lines)}): {n} in code, {a} allowed. Use SimPace.Until / '
                         f'SimPace.Settle (SimPace.cs), or add it to fixed-timers-allowlist.tsv with its class and the reason it must stay fixed.')
    for h in hits:
        if not h.get('jittered'):
            probs.append(f'UNJITTERED fixed timer {h["call"]} in {h["file"]} (line {h["line"]}): a timer that must stay fixed needs random '
                         f'variance: Jitter.Of(..) in C#, sleep "$(jitter N)" in shell, time.sleep(jitter(N)) in Python.')
    for k, (a, _) in sorted(allow.items()):
        if have.get(k, 0) < a:
            probs.append(f'STALE allow-list entry {k[1]} in {k[0]}: {a} allowed, {have.get(k, 0)} in code. Lower or remove the entry.')
    return probs


def main(argv):
    cmd = argv[1] if len(argv) > 1 else 'check'
    if cmd == 'check':
        p = check()
        for x in p:
            print(x)
        print('fixed timers: OK' if not p else f'fixed timers: {len(p)} problem(s)')
        return 1 if p else 0
    if cmd == 'list':
        h = scan()
        if '--json' in argv:
            json.dump(h, sys.stdout, indent=1)
        else:
            for x in h:
                print(f"{x['file']}:{x['line']}\t{x['call']}")
        return 0
    if cmd == 'counts':
        c = Counter()
        for _, (_, rows) in load_allow().items():
            for n, cls, _ in rows:
                c[cls] += n
        for k in CLASSES:
            print(f'{k}\t{c.get(k, 0)}')
        print(f'total\t{sum(c.values())}')
        return 0
    print(__doc__)
    return 2


if __name__ == '__main__':
    sys.exit(main(sys.argv))
