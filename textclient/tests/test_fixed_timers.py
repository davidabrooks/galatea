"""Guard (2026-11-30, David: "you shouldn't use fixed timers anywhere if possible"): no new fixed-literal timer creeps into the client.
Every remaining one is on textclient/fixed-timers-allowlist.tsv with its class and reason (scripts/fixed_timers.py)."""
import os, sys, importlib

ROOT = os.path.dirname(os.path.dirname(os.path.dirname(os.path.abspath(__file__))))
sys.path.insert(0, os.path.join(ROOT, 'scripts'))
ft = importlib.import_module('fixed_timers')


def test_no_fixed_timer_outside_the_allow_list():
    problems = ft.check()
    assert not problems, '\n'.join(problems)


def _tree(tmp_path, cs, sh=''):
    d = tmp_path / 'textclient' / 'galatay-text'; d.mkdir(parents=True)
    (d / 'X.cs').write_text(cs)
    (tmp_path / 'textclient' / 'run.sh').write_text(sh)
    (tmp_path / 'scripts').mkdir()
    return tmp_path


def test_scanner_flags_literals_and_ignores_measured_waits(tmp_path):
    root = _tree(tmp_path, '\n'.join([
        'await Task.Delay(1500, ct);',                         # fixed: flagged
        'Thread.Sleep(200);',                                  # fixed: flagged
        'using var c = new CancellationTokenSource(30000);',   # fixed deadline: flagged
        'await SimPace.Settle(1500, ct);',                     # scaled: fine
        'await SimPace.Until(() => done, 4000, ct);',          # event wait: fine
        'using var c2 = new CancellationTokenSource(SimPace.Ms(45000));',   # stretched deadline: fine
        'await Task.Delay(SimPace.Ms(i == 1 ? a : 300));',     # stretched: fine
        'await Task.Delay(ms, ct);',                           # variable: its own kind (jitter check below)
        'if (!await gate.WaitAsync(0)) return;',               # try-lock: fine
        '// await Task.Delay(9999);',                          # comment: fine
        'Log("x", "Task.Delay(5)");',                          # inside a string: fine
    ]), sh='sleep 3\nfor i in 1 2; do sleep 0.5; done\n# sleep 9\n')
    calls = sorted(h['call'] for h in ft.scan(str(root)) if h['kind'] == 'literal')
    assert calls == sorted(['Task.Delay(1500,ct)', 'Thread.Sleep(200)', 'newCancellationTokenSource(30000)', 'sleep3', 'sleep0.5'])


def test_check_reports_new_and_stale_entries(tmp_path):
    root = _tree(tmp_path, 'await Task.Delay(Jitter.Of(1500), ct);\nawait Task.Delay(Jitter.Of(1500), ct);\n')
    allow = tmp_path / 'allow.tsv'
    allow.write_text('textclient/galatay-text/X.cs\tTask.Delay(1500,ct)\t1\tkeep-human\tpause\n')
    p = ft.check(str(root), str(allow))
    assert len(p) == 1 and p[0].startswith('NEW fixed timer Task.Delay(1500,ct)')
    allow.write_text('textclient/galatay-text/X.cs\tTask.Delay(1500,ct)\t3\tkeep-human\tpause\n')
    p = ft.check(str(root), str(allow))
    assert len(p) == 1 and p[0].startswith('STALE')
    allow.write_text('textclient/galatay-text/X.cs\tTask.Delay(1500,ct)\t1\tkeep-human\tpause\n'
                     'textclient/galatay-text/X.cs\tTask.Delay(1500,ct)\t1\tkeep-poll\tsettle\n')
    assert ft.check(str(root), str(allow)) == []


def test_every_allow_list_row_has_a_known_class_and_a_reason():
    for _, (_, rows) in ft.load_allow().items():
        for n, cls, why in rows:
            assert n > 0 and cls in ft.CLASSES and why.strip()


def test_allow_listed_timers_must_carry_jitter(tmp_path):
    """David 2026-11-30: a fixed timer that must stay gets random variance, never an exact constant interval."""
    root = _tree(tmp_path, 'await Task.Delay(1500, ct);\nusing var c = new CancellationTokenSource(Jitter.Of(TimeSpan.FromSeconds(40)));\n',
                 sh='sleep 5\nsleep "$(jitter 10)"\n')
    allow = tmp_path / 'allow.tsv'
    allow.write_text('textclient/galatay-text/X.cs\tTask.Delay(1500,ct)\t1\tkeep-poll\ttick\n'
                     'textclient/galatay-text/X.cs\tnewCancellationTokenSource(TimeSpan.FromSeconds(40))\t1\tkeep-deadline\tdeadline\n'
                     'textclient/run.sh\tsleep5\t1\tkeep-process\tgrace\n'
                     'textclient/run.sh\tsleep10\t1\tkeep-process\tgrace\n')
    p = ft.check(str(root), str(allow))
    assert sorted(x.split(' in ')[0] for x in p) == ['UNJITTERED fixed timer Task.Delay(1500,ct)', 'UNJITTERED fixed timer sleep5']


def test_jitter_wrappers_keep_the_allow_list_key():
    assert ft._key('Task.Delay(Jitter.Of(Math.Min(15000, 2000 + 20 * n)), ct)') == 'Task.Delay(Math.Min(15000,2000+20*n),ct)'
    assert ft._key('sleep "$(jitter 0.5)"') == 'sleep0.5'
    assert ft._key('time.sleep(jitter(0.2))') == 'time.sleep(0.2)'


def test_variable_waits_need_jitter_or_a_listed_reason(tmp_path):
    """2026-11-30: variable waits (Task.Delay(ms), PilotTickMs, a computed backoff) get jitter too; token-only, infinite and measured
    calls are not timers; a value already jittered at its source is listed as var-prejittered / var-remaining."""
    root = _tree(tmp_path, '\n'.join([
        'await Task.Delay(ms, ct);',                                   # flagged
        'await Task.Delay(Jitter.Of(PilotTickMs), ct);',              # jittered: fine
        'await Task.Delay(Jitter.Of(FeetPollMs(a, (Now() - t).TotalSeconds)));',   # deep nesting: fine
        'await Task.Delay(RetryBackoffMs[attempt]);',                 # listed below
        'await gate.WaitAsync(ct);',                                   # token only: not a timer
        'await Task.Delay(Timeout.Infinite, ct);',                    # infinite: not a timer
        'await Task.Delay(SimPace.Ms(wait));',                        # measured: fine
    ]))
    var = [h for h in ft.scan(str(root)) if h['kind'] == 'var']
    assert sorted(h['call'] for h in var) == sorted(['Task.Delay(ms,ct)', 'Task.Delay(PilotTickMs,ct)',
                                                     'Task.Delay(FeetPollMs(a,(Now()-t).TotalSeconds))', 'Task.Delay(RetryBackoffMs[attempt])'])
    allow = tmp_path / 'allow.tsv'
    allow.write_text('textclient/galatay-text/X.cs\tTask.Delay(RetryBackoffMs[attempt])\t1\tvar-prejittered\tbackoff table is jittered\n')
    p = ft.check(str(root), str(allow))
    assert len(p) == 1 and p[0].startswith('UNJITTERED variable timer Task.Delay(ms,ct)'), p


def test_retired_todo_classes_are_refused(tmp_path):
    allow = tmp_path / 'allow.tsv'
    allow.write_text('textclient/galatay-text/X.cs\tTask.Delay(1500)\t1\ttodo-a\tlater\n')
    try:
        ft.load_allow(str(allow)); assert False, 'todo-a must be refused'
    except SystemExit as e:
        assert 'retired' in str(e)


def test_script_variable_sleeps_need_jitter(tmp_path):
    root = _tree(tmp_path, '', sh='sleep "$back"\nsleep "$(jitter "$back")"\nsleep "$(jitter 5)"\n')
    var = [h for h in ft.scan(str(root)) if h['kind'] == 'var']
    assert [h['call'] for h in var] == ['sleep"$back"']
