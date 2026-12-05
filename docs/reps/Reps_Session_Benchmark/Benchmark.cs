using System.Diagnostics;

// Synthetic sustained workload, separate from the ordinary live-stream demo.
static class Benchmark
{
    public static void Run(string[] args)
    {
        if (args.Length > 6) throw new ArgumentException(
            "Usage: --benchmark [rules=50000] [seconds=60] [workers=4] [alphabet=4096] [block=1024] [seed=42]");
        int Arg(int i, int fallback, int min, int max) => i >= args.Length ? fallback :
            int.TryParse(args[i], out int n) && n >= min && n <= max ? n :
            throw new ArgumentException($"Benchmark argument {i+1} must be {min}..{max}.");
        int n = Arg(0, 50000, 1, 2000000), seconds = Arg(1, 60, 1, 86400),
            workers = Arg(2, 4, 1, 256), alphabet = Arg(3, 4096, 16, 1000000),
            block = Arg(4, 1024, 1, 65536), seed = Arg(5, 42, 0, int.MaxValue);
        Console.WriteLine($"Generating {n:N0} rules; {alphabet:N0} symbols; seed {seed}...");
        var setup = Stopwatch.StartNew();
        var (rules, input) = Generate(n, alphabet, seed);
        int sets = rules.Count(r => r.Members.Length != 0);
        long edges = rules.Sum(r => (long)r.Edges.Count);
        long states = rules.Where(r => r.Members.Length == 0).Sum(r =>
            (long)r.Edges.SelectMany(e => new[] { e.From, e.To }).Concat(r.Reports.Keys).Append(0).Distinct().Count());
        var engine = new RepsEngine(rules, workers);
        Console.WriteLine($"{n-sets:N0} NFAs (including branched NFAs), {sets:N0} native sets, {states:N0} NFA states, {edges:N0} edges");
        Console.WriteLine($"{engine.PartitionCount} partitions; {Environment.ProcessorCount} logical CPUs visible; block {block:N0}; setup {setup.Elapsed.TotalSeconds:F2}s");
        Console.WriteLine($"Input: {input.Length:N0} pre-generated symbols, random noise + planted patterns; repeated continuously without resetting state.");
        Console.WriteLine("Warming up for about 2 seconds...");
        int offset = 0;
        long Step(out int length)
        {
            length = Math.Min(block, input.Length - offset);
            long result = engine.ProcessBlock(input, offset, length);
            offset += length;
            if (offset == input.Length) offset = 0;
            return result;
        }
        var warm = Stopwatch.StartNew();
        while (warm.Elapsed.TotalSeconds < 2) Step(out _);
        engine.Reset(); offset = 0;
        long symbols = 0, hits = 0, previousSymbols = 0, previousHits = 0;
        double previousTime = 0, lastBlockMs = 0, maxBlockMs = 0;
        using var cancel = new CancellationTokenSource();
        ConsoleCancelEventHandler stop = (_, e) => { e.Cancel = true; cancel.Cancel(); };
        Console.CancelKeyPress += stop;
        Console.WriteLine("Running (Ctrl+C to stop after current block)...");
        Console.WriteLine(" seconds       symbols    symbols/sec     hits/sec    block ms    managed MB");
        var timer = Stopwatch.StartNew();
        try
        {
            while (timer.Elapsed.TotalSeconds < seconds && !cancel.IsCancellationRequested)
            {
                long t0 = Stopwatch.GetTimestamp();
                hits += Step(out int count);
                lastBlockMs = Stopwatch.GetElapsedTime(t0).TotalMilliseconds;
                maxBlockMs = Math.Max(maxBlockMs, lastBlockMs);
                symbols += count;
                double now = timer.Elapsed.TotalSeconds;
                if (now - previousTime >= 1)
                {
                    double elapsed = now - previousTime;
                    Console.WriteLine($"{now,8:F1}{symbols,14:N0}{(symbols-previousSymbols)/elapsed,15:N0}{(hits-previousHits)/elapsed,13:N0}{lastBlockMs,12:F2}{GC.GetTotalMemory(false)/1e6,14:F1}");
                    previousTime = now; previousSymbols = symbols; previousHits = hits;
                }
            }
        }
        finally { Console.CancelKeyPress -= stop; }
        double total = timer.Elapsed.TotalSeconds;
        Console.WriteLine($"\nElapsed: {total:F2}s; symbols: {symbols:N0}; recognitions: {hits:N0}");
        Console.WriteLine($"Throughput: {symbols/total:N0} input symbols/sec; {hits/total:N0} recognitions/sec");
        Console.WriteLine($"Logical rule-symbol exposures: {(double)n*symbols:N0} ({n* (symbols/total):N0}/sec; not actual transition evaluations)");
        Console.WriteLine($"Maximum observed block processing time: {maxBlockMs:F2} ms; block size: {block:N0}");
        Console.WriteLine("Timing excludes generation/loading and warmup, includes progress printing; no individual report sorting or printing.");
        GC.KeepAlive(rules);
    }

    // 75% ordered paths, 12.5% branched NFAs, 12.5% unordered sets.
    // Intern the symbol vocabulary via this single table rather than generating strings during timing.
    private static (List<Rule>, string[]) Generate(int n, int alphabet, int seed)
    {
        var random = new Random(seed);
        var vocabulary = Enumerable.Range(0, alphabet).Select(i => $"s{i}").ToArray();
        var rules = new List<Rule>(n);
        var patterns = new List<string[]>(n);
        for (int i = 0; i < n; i++)
        {
            int length = random.Next(3, 17);
            var chosen = new HashSet<int>();
            var pattern = new string[length];
            for (int j = 0; j < length; j++)
            {
                int s;
                do { s = random.Next(alphabet); } while (i % 8 == 0 && !chosen.Add(s));
                pattern[j] = vocabulary[s];
            }
            var r = new Rule($"r{i}");
            if (i % 8 == 0) { r.Members = pattern; r.SetReport = "recognized"; }
            else
            {
                for (int j = 0; j < length; j++) r.Edges.Add(new(j, pattern[j], j+1));
                if (i % 8 == 1)
                {
                    // Two paths consume the same prefix, then converge at state 3.
                    r.Edges.Add(new(1, pattern[1], length+1));
                    r.Edges.Add(new(length+1, pattern[2], 3));
                    // Also accept an alternate second symbol on the branch.
                    string alternate;
                    do { alternate = vocabulary[random.Next(alphabet)]; } while (alternate == pattern[1]);
                    r.Edges.Add(new(1, alternate, length+1));
                }
                r.Reports.Add(length, "recognized");
            }
            rules.Add(r); patterns.Add(pattern);
        }
        var input = new string[262144];
        for (int i = 0; i < input.Length; i++) input[i] = vocabulary[random.Next(alphabet)];
        for (int i = 0; i+16 <= input.Length; i += 32)
        {
            var p = patterns[random.Next(patterns.Count)];
            Array.Copy(p, 0, input, i, p.Length);
        }
        return (rules, input);
    }

    public static void Check()
    {
        var (rules, input) = Generate(256, 128, 42);
        var reference = new RepsEngine(rules, 1);
        long expected = 0;
        foreach (string s in input.Take(4096)) expected += reference.ProcessSymbol(s).Length;
        foreach (int workers in new[] {1, 4})
        {
            var engine = new RepsEngine(rules, workers);
            long actual = 0;
            for (int i=0; i<4096; i+=127) actual += engine.ProcessBlock(input, i, Math.Min(127,4096-i));
            if (actual != expected || expected == 0) throw new Exception("Benchmark block count differs from streaming count.");
        }
        Console.WriteLine($"PASS: benchmark block counts agree with ordinary streaming ({expected:N0} recognitions).");
    }
}
