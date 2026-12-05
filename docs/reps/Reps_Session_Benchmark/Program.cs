// Reps Lite: a teaching implementation inspired by the original Reps engine.
// One ordered input stream; independent rule partitions; no external packages.
using System.Diagnostics;

try
{
    if (args.Length > 0 && args[0].StartsWith("--session", StringComparison.Ordinal))
    { SessionCommand.Run(args); return 0; }
    if (args is ["--self-test"]) { SelfTest.Run(); Benchmark.Check(); return 0; }
    if (args.Length > 0 && args[0] == "--benchmark") { Benchmark.Run(args[1..]); return 0; }
    if (args.Length is < 1 or > 3)
    {
        Console.Error.WriteLine("Usage: dotnet run -- RULES [WORKERS] [SYMBOL_FILE]");
        return 2;
    }
    int workers = args.Length >= 2 ? int.Parse(args[1]) : 4;
    var engine = new RepsEngine(RuleFile.Load(File.ReadLines(args[0])), workers);
    Console.Error.WriteLine($"Loaded {engine.RuleCount} rules in {engine.PartitionCount} partitions.");
    using TextReader input = args.Length == 3 ? File.OpenText(args[2]) : Console.In;
    long position = 0, hitCount = 0;
    var timer = Stopwatch.StartNew();
    while (input.ReadLine() is string line)
    {
        foreach (string symbol in RuleFile.Tokens(line))
        {
            if (symbol == ":reset") { engine.Reset(); continue; }
            position++;
            foreach (Hit hit in engine.ProcessSymbol(symbol))
            {
                Console.WriteLine($"{position}\t{symbol}\t{hit.Rule}\t{hit.Symbol}");
                hitCount++;
            }
        }
    }
    Console.Error.WriteLine($"{position:N0} symbols, {hitCount:N0} recognitions; {timer.Elapsed.TotalMilliseconds:F1} ms (includes input/output and idle time).");
    return 0;
}
catch (Exception ex)
{
    Console.Error.WriteLine(ex.Message);
    return 1;
}

record struct Hit(string Rule, string Symbol);
record struct Edge(int From, string Symbol, int To);

// A rule has either NFA transitions or an unordered set of members.
sealed class Rule(string name)
{
    public string Name { get; } = name;
    public List<Edge> Edges { get; } = new();
    public Dictionary<int, string> Reports { get; } = new();
    public string[] Members { get; set; } = [];
    public string SetReport { get; set; } = "";
}

// A native set recognizer. Duplicate arrivals do not count twice.
sealed class SetRecognizer(string name, string report, int size)
{
    private readonly ulong required = size == 64 ? ulong.MaxValue : (1UL << size) - 1;
    private ulong remaining = size == 64 ? ulong.MaxValue : (1UL << size) - 1;
    public void Reset() => remaining = required;
    public void Observe(ulong bit, List<Hit> hits)
    {
        remaining &= ~bit;
        if (remaining == 0) { hits.Add(new(name, report)); Reset(); }
    }
}

// A partition owns its complete NFAs and sets; it shares no mutable state
// with other partitions. Local state IDs are unique across its NFAs.
sealed class Partition
{
    private readonly List<Dictionary<string, List<int>>> outgoing = new();
    private readonly Dictionary<int, Hit> reports = new();
    private readonly Dictionary<string, List<int>> starts = new(StringComparer.Ordinal);
    private readonly Dictionary<string, List<(SetRecognizer Set, ulong Bit)>> setIndex = new(StringComparer.Ordinal);
    private readonly List<SetRecognizer> sets = new();
    private Dictionary<string, List<int>> active = new(StringComparer.Ordinal);
    private Dictionary<string, List<int>> next = new(StringComparer.Ordinal);
    private readonly HashSet<int> reached = new();
    public List<Hit> Hits { get; } = new();

    private static void Add<T>(Dictionary<string, List<T>> index, string symbol, T value)
    {
        if (!index.TryGetValue(symbol, out var values)) index[symbol] = values = new();
        values.Add(value);
    }

    public void Load(Rule rule)
    {
        if (rule.Members.Length != 0)
        {
            var set = new SetRecognizer(rule.Name, rule.SetReport, rule.Members.Length);
            sets.Add(set);
            for (int i = 0; i < rule.Members.Length; i++) Add(setIndex, rule.Members[i], (set, 1UL << i));
            return;
        }
        // Compact even when the input uses sparse state numbers.
        var ids = new Dictionary<int, int>();
        int Map(int id)
        {
            if (!ids.TryGetValue(id, out int mapped))
            {
                mapped = outgoing.Count;
                ids.Add(id, mapped);
                outgoing.Add(new(StringComparer.Ordinal));
            }
            return mapped;
        }
        Map(0);
        foreach (Edge edge in rule.Edges)
        {
            int from = Map(edge.From), to = Map(edge.To);
            if (edge.From == 0) Add(starts, edge.Symbol, to);
            else Add(outgoing[from], edge.Symbol, to);
        }
        foreach (var (state, symbol) in rule.Reports) reports.Add(Map(state), new(rule.Name, symbol));
    }

    public void Reset()
    {
        active.Clear(); next.Clear(); reached.Clear(); Hits.Clear();
        foreach (var set in sets) set.Reset();
    }

    public void ProcessSymbol(string symbol)
    {
        Hits.Clear(); reached.Clear(); next.Clear();
        // Only look at transitions that accept this symbol (or wildcard).
        Follow(starts, symbol); Follow(starts, "*");
        Follow(active, symbol); Follow(active, "*");
        // Transitions activated here cannot consume the same symbol twice.
        (active, next) = (next, active);
        next.Clear();
        if (setIndex.TryGetValue(symbol, out var members))
            foreach (var (set, bit) in members) set.Observe(bit, Hits);
    }

    private void Follow(Dictionary<string, List<int>> index, string symbol)
    {
        if (!index.TryGetValue(symbol, out var destinations)) return;
        foreach (int state in destinations)
        {
            if (!reached.Add(state)) continue; // merge nondeterministic paths
            if (reports.TryGetValue(state, out Hit hit)) Hits.Add(hit);
            foreach (var (label, targets) in outgoing[state])
                foreach (int target in targets) Add(next, label, target);
        }
    }
}

// The original Reps also distributed NFAs round-robin and used Parallel.ForEach.
sealed class RepsEngine
{
    private readonly Partition[] partitions;
    public int RuleCount { get; }
    public int PartitionCount => partitions.Length;
    public RepsEngine(IReadOnlyList<Rule> rules, int workers)
    {
        if (workers is < 1 or > 256) throw new ArgumentException("Workers must be 1..256.");
        if (rules.Count == 0) throw new ArgumentException("No rules loaded.");
        RuleCount = rules.Count;
        partitions = Enumerable.Range(0, Math.Min(workers, rules.Count)).Select(_ => new Partition()).ToArray();
        for (int i = 0; i < rules.Count; i++) partitions[i % partitions.Length].Load(rules[i]);
    }
    // Call serially: the barrier between symbols preserves stream order.
    public Hit[] ProcessSymbol(string symbol)
    {
        if (symbol is "*" or ":reset") throw new ArgumentException("Reserved symbol.");
        if (partitions.Length == 1) partitions[0].ProcessSymbol(symbol);
        else Parallel.ForEach(partitions, new ParallelOptions { MaxDegreeOfParallelism = partitions.Length }, p => p.ProcessSymbol(symbol));
        // Deterministic reporting regardless of thread scheduling.
        return partitions.SelectMany(p => p.Hits).OrderBy(h => h.Rule, StringComparer.Ordinal)
            .ThenBy(h => h.Symbol, StringComparer.Ordinal).ToArray();
    }
    // Count-only benchmark: each partition consumes the same ordered block.
    // No per-symbol inter-partition barrier is needed because there is no feedback.
    // State is retained across blocks; individual reports are not sorted or returned.
    public long ProcessBlock(string[] symbols, int offset, int count)
    {
        long hits = 0;
        long RunPartition(Partition p)
        {
            long local = 0;
            for (int i = offset; i < offset + count; i++)
            {
                p.ProcessSymbol(symbols[i]);
                local += p.Hits.Count;
            }
            return local;
        }
        if (partitions.Length == 1) return RunPartition(partitions[0]);
        Parallel.ForEach(partitions, new ParallelOptions { MaxDegreeOfParallelism = partitions.Length },
            p => Interlocked.Add(ref hits, RunPartition(p)));
        return hits;
    }
    public void Reset() { foreach (var p in partitions) p.Reset(); }
}

static class RuleFile
{
    public static string[] Tokens(string line) => line.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)
        .TakeWhile(t => !t.StartsWith('#')).ToArray();
    public static List<Rule> Load(IEnumerable<string> lines)
    {
        var rules = new List<Rule>();
        var names = new HashSet<string>(StringComparer.Ordinal);
        Rule? current = null;
        int lineNumber = 0;
        foreach (string line in lines)
        {
            lineNumber++;
            var t = Tokens(line);
            if (t.Length == 0) continue;
            Exception Error(string why) => new FormatException($"Rules line {lineNumber}: {why}");
            int State(string s) => int.TryParse(s, out int id) && id >= 0 ? id : throw Error("Invalid state ID.");
            if (current != null)
            {
                if (t is ["edge", var from, var label, var to]) current.Edges.Add(new(State(from), label, State(to)));
                else if (t is ["report", var id, var output])
                {
                    if (!current.Reports.TryAdd(State(id), output)) throw Error("Duplicate report state.");
                }
                else if (t is ["end"])
                {
                    if (current.Reports.Count == 0) throw Error("NFA needs a report.");
                    current = null;
                }
                else throw Error("Expected edge, report, or end.");
                continue;
            }
            if (t.Length < 2 || !names.Add(t[1])) throw Error("Missing or duplicate rule name.");
            var rule = new Rule(t[1]);
            if (t is ["nfa", _]) current = rule;
            else if (t.Length >= 4 && t[0] == "sequence")
            {
                for (int i = 3; i < t.Length; i++) rule.Edges.Add(new(i - 3, t[i], i - 2));
                rule.Reports.Add(t.Length - 3, t[2]);
            }
            else if (t.Length >= 4 && t[0] == "set")
            {
                rule.Members = t[3..]; rule.SetReport = t[2];
                if (rule.Members.Length > 64 || rule.Members.Distinct(StringComparer.Ordinal).Count() != rule.Members.Length || rule.Members.Any(s => s is "*" or ":reset"))
                    throw Error("Sets require 1..64 distinct, non-reserved symbols.");
            }
            else throw Error("Expected sequence, set, or nfa.");
            rules.Add(rule);
        }
        if (current != null) throw new FormatException("Missing end.");
        if (rules.Count == 0) throw new FormatException("No rules loaded.");
        if (rules.Any(r => r.Edges.Any(e => e.Symbol == ":reset"))) throw new FormatException(":reset is reserved.");
        return rules;
    }
}

static class SelfTest
{
    public static void Run()
    {
        var rules = RuleFile.Load(new[] { "sequence overlap trip A A A", "set unordered complete A B C",
            "nfa branch", "edge 0 X 1", "edge 0 X 2", "edge 1 * 3", "edge 2 Y 3", "edge 3 Z 3", "report 3 reached", "end" });
        var input = "A A A A B B C :reset A B :reset X Y Z".Split(' ');
        string[] expected = ["3:A:overlap:trip", "4:A:overlap:trip", "7:C:unordered:complete", "11:Y:branch:reached", "12:Z:branch:reached"];
        foreach (int count in new[] { 1, 4 })
        {
            var engine = new RepsEngine(rules, count);
            var actual = new List<string>(); int i = 0;
            foreach (string symbol in input)
            {
                if (symbol == ":reset") { engine.Reset(); continue; }
                i++;
                actual.AddRange(engine.ProcessSymbol(symbol).Select(h => $"{i}:{symbol}:{h.Rule}:{h.Symbol}"));
            }
            if (!actual.SequenceEqual(expected)) throw new Exception($"Self-test failed ({count} workers): {string.Join(", ", actual)}");
        }
        // Verify larger example if invoked from the project directory.
        var many = RuleFile.Load(File.ReadLines("examples/rules_306.txt"));
        var a = new RepsEngine(many, 1); var b = new RepsEngine(many, 4);
        int hits = 0;
        foreach (var s in File.ReadLines("examples/symbols_306.txt").SelectMany(RuleFile.Tokens))
        {
            if (s == ":reset") { a.Reset(); b.Reset(); continue; }
            var x = a.ProcessSymbol(s); var y = b.ProcessSymbol(s);
            if (!x.SequenceEqual(y)) throw new Exception("Parallel output differs.");
            hits += x.Length;
        }
        if (hits != 308) throw new Exception($"Expected 308 recognitions, got {hits}.");
        Console.WriteLine("PASS: overlap, sets, reset, branches, wildcard, loops, 306 rules / 308 recognitions, one/four partitions.");
    }
}
