#!/usr/bin/env python3
"""patience.py patch <directory with the solution>: every time that Fray learns whether it was worth it to wait for threads that are away, it writes a
line to the file $PATIENCE_LOG.<process>. patience.py sum <files…>: counts them."""
import collections, re, sys

def patch(root):
    path = root + '/src/Fray/Core/Absences.cs'
    text = open(path, encoding='utf-8').read()
    def edit(old, new):
        nonlocal text
        assert text.count(old) == 1, (text.count(old), old)
        text = text.replace(old, new)
    edit('''            // At the beginning, the latest step of the others may have helped.
            if (time > MaxTimeToArriveMs)
''', '''            Log(time > MaxTimeToArriveMs ? "win" : "unclear", time, _delay, patience);
            // At the beginning, the latest step of the others may have helped.
            if (time > MaxTimeToArriveMs)
''')
    edit('''        patienceLeftMs -= time;
''', '''        _endOfWait = Stopwatch.GetTimestamp();
        patienceLeftMs -= time;
''')
    edit('''            patience.Lose();
        }
        // It only counts once.
''', '''            patience.Lose();
            Log("over", time, 0, patience);
        }
        // It only counts once.
''')
    edit('''            // Without that step, one could have waited forever.
''', '''            if (absence.InVain is { } inVain)
            {
                Log("lose", Stopwatch.GetElapsedTime(absence.Start).TotalMilliseconds, Stopwatch.GetElapsedTime(_endOfWait).TotalMilliseconds, inVain);
            }
            // Without that step, one could have waited forever.
''')
    edit('''        var spinner = new SpinWait();
        while (!AnyIsBack)
        {
            if (Stopwatch.GetElapsedTime(end).TotalMilliseconds > limitMs)
            {
                return false;
            }
            Pause(ref spinner);
        }
        return true;
''', '''        var spinner = new SpinWait();
        while (!AnyIsBack)
        {
            if (Stopwatch.GetElapsedTime(end).TotalMilliseconds > limitMs)
            {
                return false;
            }
            Pause(ref spinner);
        }
        _delay = Stopwatch.GetElapsedTime(end).TotalMilliseconds;
        return true;
''')
    edit('''        var isBack = _elsewhere.Wait(() => AnyIsBack, Math.Min(milliseconds''', '''        _delay = 0;
        var isBack = _elsewhere.Wait(() => AnyIsBack, Math.Min(milliseconds''')
    edit('''    /// <summary>Counts how many there were.</summary>
''', '''    private static readonly string? LogFile = Environment.GetEnvironmentVariable("PATIENCE_LOG") is { } file ? $"{file}.{Environment.ProcessId}" : null;
    private double _delay;
    private long _endOfWait;

    /// <param name="time">How long the others have waited now, or how long the thread has been away.</param>
    /// <param name="delay">How long after the end of the wait the thread has come back.</param>
    private void Log(string what, double time, double delay, LearnedPatience patience)
    {
        if (LogFile != null)
        {
            lock (LogFile)
            {
                File.AppendAllText(LogFile, FormattableString.Invariant(
                    $"{(patience == _lookout.WithTime ? "time" : "locks")} {what} {time:F2} {delay:F2} {patience.Milliseconds:F0}\\n"));
            }
        }
    }

    /// <summary>Counts how many there were.</summary>
''')
    open(path, 'w', encoding='utf-8').write(text)

def summarize(paths):
    cases = collections.defaultdict(list)
    for path in paths:
        for line in open(path):
            kind, what, time, delay, left = line.split()
            cases[kind, what].append((float(time), float(delay), float(left)))
    for key in sorted(cases):
        rows = cases[key]
        delays = sorted(row[1] for row in rows)
        late = [d for d in delays if d > 0]
        print(f'{key[0]:6} {key[1]:8} {len(rows):6}  delays > 0: {len(late):5}, > 2: {sum(d > 2 for d in delays):5}, > 5: {sum(d > 5 for d in delays):5}, '
              f'> 10: {sum(d > 10 for d in delays):5}, median {delays[len(delays) // 2]:.2f}, least patience left {min(row[2] for row in rows):.0f}')
    for kind in 'time', 'locks':
        wins, losses = len(cases[kind, 'win']), len(cases[kind, 'lose'])
        if wins + losses:
            print(f'{kind}: {100 * losses / (wins + losses):.1f} % of {wins + losses} looked as if they had been in vain')

if sys.argv[1] == 'patch':
    patch(sys.argv[2])
else:
    summarize(sys.argv[2:])
