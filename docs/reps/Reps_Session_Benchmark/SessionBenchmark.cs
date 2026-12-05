using System.Diagnostics;

static class SessionBenchmark
{
    public static void Run(string[] args)
    {
        if (args.Length > 8) throw new ArgumentException("Expected: rules seconds workers alphabet block sessions itemsPerSession seed");
        int Arg(int i, int fallback, int min, int max) => i >= args.Length ? fallback :
            int.TryParse(args[i], out int n) && n >= min && n <= max ? n :
            throw new ArgumentException($"Session benchmark argument {i+1} must be {min}..{max}.");
        int n = Arg(0, 50000, 1, 2000000), seconds = Arg(1, 60, 1, 86400),
            workers = Arg(2, 4, 1, 256), alphabet = Arg(3, 200000, 16, 1000000),
            block = Arg(4, 1024, 1, 65536), slots = Arg(5, 1000, 1, 10000),
            items = Arg(6, 32, 16, 1024), seed = Arg(7, 42, 0, int.MaxValue);
        var setup = Stopwatch.StartNew();
        Console.WriteLine($"Generating {n:N0} rules, {alphabet:N0} symbols, {slots:N0} session slots, {items:N0} items/session, seed {seed}...");
        var (rules, input) = Generate(n, alphabet, slots, items, seed);
        var engine = new SessionEngine(rules, workers);
        int sets = rules.Count(r => r.Members.Length != 0);
        Console.WriteLine($"{sets:N0} native sets, {n-sets:N0} NFAs; {workers} session partitions; {Environment.ProcessorCount} logical CPUs visible; setup {setup.Elapsed.TotalSeconds:F2}s");
        Console.WriteLine($"{input.Length:N0} pre-generated interleaved events (including END); block {block:N0}; up to {(long)n*slots:N0} logical rule/session pairs, not allocated in advance.");
        Console.WriteLine("50% sets, 37.5% sequences, 12.5% branching NFAs (rounded for small populations); planted matches plus uniform random noise.");
        int offset = 0;
        BlockCounts Step()
        {
            int length = Math.Min(block, input.Length-offset);
            var result = engine.ProcessBlock(input, offset, length);
            offset += length; if (offset == input.Length) offset = 0;
            return result;
        }
        Console.WriteLine("Warming up for about 2 seconds...");
        var warm = Stopwatch.StartNew(); while (warm.Elapsed.TotalSeconds < 2) Step();
        engine.Reset(); offset = 0;
        GC.Collect(); GC.WaitForPendingFinalizers(); GC.Collect();
        long baseline = GC.GetTotalMemory(false);
        var totals = new BlockCounts(); var previous = new BlockCounts();
        double previousTime = 0, maxBlockMs = 0;
        long sampledMaxSessions = 0, sampledMaxSets = 0, sampledMaxStates = 0, sampledMaxMemory = baseline;
        void Sample(double now, double blockMs, bool print)
        {
            var stats = engine.Stats(); long bytes = GC.GetTotalMemory(false);
            sampledMaxSessions = Math.Max(sampledMaxSessions, stats.Sessions);
            sampledMaxSets = Math.Max(sampledMaxSets, stats.TrackedSets);
            sampledMaxStates = Math.Max(sampledMaxStates, stats.ActiveStates);
            sampledMaxMemory = Math.Max(sampledMaxMemory, bytes);
            if (print)
            {
                double dt = Math.Max(now-previousTime, 0.000001);
                Console.WriteLine($"{now,7:F1}{(totals.Symbols-previous.Symbols)/dt,13:N0}{(totals.Hits-previous.Hits)/dt,12:N0}{(totals.Ends-previous.Ends)/dt,11:N0}{stats.Sessions,10:N0}{stats.TrackedSets,14:N0}{stats.ActiveStates,12:N0}{blockMs,11:F2}{bytes/1e6,12:F1}");
                previous = totals; previousTime = now;
            }
        }
        using var cancel = new CancellationTokenSource();
        ConsoleCancelEventHandler stop = (_, e) => { e.Cancel = true; cancel.Cancel(); };
        Console.CancelKeyPress += stop;
        Console.WriteLine($"Managed memory before timed run: {baseline/1e6:F1} MB");
        Console.WriteLine("   secs   items/sec    hits/sec   ends/sec      live  tracked sets  NFA states   block ms  managed MB");
        var timer = Stopwatch.StartNew();
        try
        {
            while (timer.Elapsed.TotalSeconds < seconds && !cancel.IsCancellationRequested)
            {
                long t0 = Stopwatch.GetTimestamp(); totals += Step();
                double ms = Stopwatch.GetElapsedTime(t0).TotalMilliseconds;
                maxBlockMs = Math.Max(maxBlockMs, ms);
                double now = timer.Elapsed.TotalSeconds;
                if (now-previousTime >= 1) Sample(now, ms, true);
            }
        }
        finally { Console.CancelKeyPress -= stop; }
        timer.Stop(); double elapsed = timer.Elapsed.TotalSeconds;
        Sample(elapsed, 0, false);
        Console.WriteLine($"\nElapsed: {elapsed:F2}s; {totals.Symbols:N0} items; {totals.Ends:N0} END events; {totals.Hits:N0} recognitions");
        Console.WriteLine($"Throughput: {totals.Symbols/elapsed:N0} items/sec; {(totals.Symbols+totals.Ends)/elapsed:N0} total events/sec; {totals.Hits/elapsed:N0} recognitions/sec");
        Console.WriteLine($"Sampled maxima: {sampledMaxSessions:N0} live sessions, {sampledMaxSets:N0} tracked set/session entries (including completed), {sampledMaxStates:N0} active NFA states, {sampledMaxMemory/1e6:F1} MB managed memory");
        Console.WriteLine($"Maximum block time: {maxBlockMs:F2} ms (buffered dispatch/processing, not individual latency)");
        // Explicitly end all slots, outside the timed run; this also tests cleanup.
        var ends = Enumerable.Range(0, slots).Select(i => new SessionEvent(i, "END")).ToArray();
        for (int i = 0; i < ends.Length; i += block) engine.ProcessBlock(ends, i, Math.Min(block, ends.Length-i));
        if (engine.Stats() != new SessionStats()) throw new Exception("Session cleanup failed.");
        GC.Collect(); GC.WaitForPendingFinalizers(); GC.Collect();
        Console.WriteLine($"After END for every slot: zero live sessions, zero tracked sets, zero active NFA states; {GC.GetTotalMemory(false)/1e6:F1} MB managed memory after collection.");
        Console.WriteLine("Timing excludes generation, warm-up and final cleanup; includes routing, counting and progress sampling/printing. No individual reports delivered. Memory is managed heap, not process RAM; maxima are sampled, not instantaneous peaks.");
        GC.KeepAlive(rules); GC.KeepAlive(input); GC.KeepAlive(engine);
    }

    private static (List<Rule>, SessionEvent[]) Generate(int n, int alphabet, int slots, int items, int seed)
    {
        var rng = new Random(seed);
        var vocabulary = Enumerable.Range(0, alphabet).Select(i => $"s{i}").ToArray();
        var rules = new List<Rule>(n); var patterns = new List<string[]>(n);
        for (int i = 0; i < n; i++)
        {
            int length = rng.Next(3, 17);
            var pattern = new string[length]; var chosen = new HashSet<int>();
            bool isSet = i%8 < 4;
            for (int j = 0; j < length; j++)
            {
                int s; do { s = rng.Next(alphabet); } while (isSet && !chosen.Add(s));
                pattern[j] = vocabulary[s];
            }
            var rule = new Rule($"r{i}");
            var planted = (string[])pattern.Clone();
            if (isSet)
            {
                rule.Members = pattern; rule.SetReport = "recognized";
                // Shuffle the planted set so its order doesn't imply a sequence.
                for (int j = planted.Length-1; j > 0; j--) { int k = rng.Next(j+1); (planted[j], planted[k]) = (planted[k], planted[j]); }
            }
            else
            {
                for (int j = 0; j < length; j++) rule.Edges.Add(new(j, pattern[j], j+1));
                if (i%8 == 4)
                {
                    // Same prefix, alternative second step; two possible paths on the original step.
                    rule.Edges.Add(new(1, pattern[1], length+1));
                    rule.Edges.Add(new(length+1, pattern[2], 3));
                    string alt; do { alt = vocabulary[rng.Next(alphabet)]; } while (alt == pattern[1]);
                    rule.Edges.Add(new(1, alt, length+1));
                    if (rng.Next(2) == 0) planted[1] = alt;
                }
                rule.Reports.Add(length, "recognized");
            }
            rules.Add(rule); patterns.Add(planted);
        }
        // Each slot independently alternates an item stream and END. IDs are reusable
        // after END. First visit every slot, then choose randomly among all slots.
        // Close any still-open lifecycles at buffer end so repeating is well-defined.
        var input = new List<SessionEvent>(262144+slots);
        var cursors = new int[slots]; var plans = new string[slots][];
        void AddEvent(int id)
        {
            int pos = cursors[id];
            if (pos == items) { input.Add(new(id, "END")); cursors[id] = 0; return; }
            if (pos == 0)
            {
                var plan = plans[id] ??= new string[items];
                for (int j = 0; j < items; j++) plan[j] = vocabulary[rng.Next(alphabet)];
                var pattern = patterns[rng.Next(n)]; int at = rng.Next(items-pattern.Length+1);
                Array.Copy(pattern, 0, plan, at, pattern.Length);
            }
            input.Add(new(id, plans[id][pos])); cursors[id]++;
        }
        for (int i = 0; i < slots; i++) AddEvent(i);
        while (input.Count < 262144) AddEvent(rng.Next(slots));
        for (int i = 0; i < slots; i++) if (cursors[i] != 0) input.Add(new(i, "END"));
        return (rules, input.ToArray());
    }
}
