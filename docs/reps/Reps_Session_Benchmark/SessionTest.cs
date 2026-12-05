// Independent, deliberately slow reference: scan rules and their raw edges.
// Compare exact reports per event, then compare count-only parallel blocks.
sealed class SessionReference(IReadOnlyList<Rule> rules)
{
    private sealed class Context
    {
        public readonly HashSet<string> Items = new(StringComparer.Ordinal);
        public readonly HashSet<string> Completed = new(StringComparer.Ordinal);
        public readonly Dictionary<string, HashSet<int>> States = new(StringComparer.Ordinal);
    }
    private readonly Dictionary<int, Context> sessions = new();
    public Hit[] Process(SessionEvent ev)
    {
        if (ev.IsEnd) { sessions.Remove(ev.SessionId); return []; }
        if (!sessions.TryGetValue(ev.SessionId, out var ctx)) sessions.Add(ev.SessionId, ctx = new());
        ctx.Items.Add(ev.Symbol);
        var hits = new List<Hit>();
        foreach (var rule in rules)
        {
            if (rule.Members.Length > 0)
            {
                if (!ctx.Completed.Contains(rule.Name) && rule.Members.All(ctx.Items.Contains))
                { ctx.Completed.Add(rule.Name); hits.Add(new(rule.Name, rule.SetReport)); }
            }
            else
            {
                if (!ctx.States.TryGetValue(rule.Name, out var previous)) previous = new();
                var next = rule.Edges.Where(e => (e.From == 0 || previous.Contains(e.From)) &&
                    (e.Symbol == ev.Symbol || e.Symbol == "*")).Select(e => e.To).ToHashSet();
                foreach (int s in next) if (rule.Reports.TryGetValue(s, out string? report)) hits.Add(new(rule.Name, report));
                ctx.States[rule.Name] = next;
            }
        }
        return hits.OrderBy(h => h.Rule, StringComparer.Ordinal).ThenBy(h => h.Symbol, StringComparer.Ordinal).ToArray();
    }
}
static class SessionTest
{
    public static void Run()
    {
        var rules = RuleFile.Load(File.ReadLines("examples/session_rules.txt"));
        var events = SessionCommand.ReadEvents(File.ReadLines("examples/session_events.txt")).ToArray();
        var expected = File.ReadLines("examples/session_expected.tsv").Skip(1).ToArray();
        foreach (int workers in new[] { 1, 4 })
        {
            var engine = new SessionEngine(rules, workers);
            var reference = new SessionReference(rules);
            var actual = new List<string>();
            for (int i = 0; i < events.Length; i++)
            {
                var ev = events[i]; var found = engine.Process(ev);
                if (!found.SequenceEqual(reference.Process(ev))) throw new Exception($"Reference mismatch at event {i+1}.");
                actual.AddRange(found.Select(h => $"{i+1}\t{ev.SessionId}\t{ev.Symbol}\t{h.Rule}\t{h.Symbol}"));
            }
            if (!actual.SequenceEqual(expected)) throw new Exception("Example differs from expected output:\n" + string.Join("\n", actual));
            if (engine.Stats() != new SessionStats()) throw new Exception("END failed to clear working state.");
        }
        // Random interleaving, wildcards, loops, overlaps, a 64-member set, and ID reuse.
        var testRules = RuleFile.Load(new[] { "set basket yes A B C", "sequence overlap yes A A A",
            "nfa branch", "edge 0 X 1", "edge 0 X 2", "edge 1 * 3", "edge 2 Y 3", "edge 3 Z 3",
            "report 3 yes", "end", "set wide done " + string.Join(" ", Enumerable.Range(0, 64).Select(i => $"w{i}")) });
        var rng = new Random(42); string[] vocab = ["A", "B", "C", "X", "Y", "Z", "END"];
        var randomEvents = Enumerable.Range(0, 12000).Select(_ => new SessionEvent(rng.Next(13), vocab[rng.Next(vocab.Length)])).ToList();
        randomEvents.AddRange(Enumerable.Range(0, 64).Select(i => new SessionEvent(42, $"w{i}")));
        randomEvents.Add(new(42, "w63"));
        randomEvents.AddRange(Enumerable.Range(0, 13).Select(i => new SessionEvent(i, "END")));
        randomEvents.Add(new(42, "END"));
        var input = randomEvents.ToArray();
        var oracle = new SessionReference(testRules);
        var exact = input.Select(oracle.Process).ToArray();
        long expectedHits = exact.Sum(x => (long)x.Length);
        if (expectedHits == 0) throw new Exception("Empty randomized reference workload.");
        foreach (int workers in new[] { 1, 4 })
        {
            var serial = new SessionEngine(testRules, workers);
            for (int i = 0; i < input.Length; i++)
                if (!serial.Process(input[i]).SequenceEqual(exact[i])) throw new Exception($"Random reference mismatch at event {i+1}.");
            foreach (int block in new[] { 1, 127, 1024 })
            {
                var parallel = new SessionEngine(testRules, workers);
                var total = new BlockCounts();
                for (int i = 0; i < input.Length; i += block)
                    total += parallel.ProcessBlock(input, i, Math.Min(block, input.Length-i));
                if (total.Hits != expectedHits || total.Symbols != input.LongCount(e => !e.IsEnd) ||
                    total.Ends != input.LongCount(e => e.IsEnd) || parallel.Stats() != new SessionStats())
                    throw new Exception($"Parallel reference mismatch ({workers} workers, block {block}).");
            }
        }
        Console.WriteLine($"PASS: {expected.Length} expected example reports; {expectedHits:N0} randomized reference reports; session isolation, END/reuse, sets, NFAs, wildcard, overlap, branch, loop, 64-member set, parallel blocks.");
    }
}
