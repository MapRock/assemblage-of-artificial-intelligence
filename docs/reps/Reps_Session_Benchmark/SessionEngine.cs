// Session-aware extension: share all compiled definitions; own mutable state by session.
record struct SessionEvent(int SessionId, string Symbol)
{
    public bool IsEnd => Symbol == "END";
}
record struct SessionStats(long Sessions, long TrackedSets, long ActiveStates);
record struct BlockCounts(long Symbols, long Ends, long Hits)
{
    public static BlockCounts operator +(BlockCounts a, BlockCounts b) =>
        new(a.Symbols+b.Symbols, a.Ends+b.Ends, a.Hits+b.Hits);
}

// Written only during construction. Afterward all workers read the same definitions.
sealed class SessionDefinitions
{
    internal readonly Dictionary<string, List<int>> Starts = new(StringComparer.Ordinal);
    internal readonly List<Dictionary<string, List<int>>?> Outgoing = new();
    internal readonly Dictionary<int, Hit> Reports = new();
    internal readonly Dictionary<string, List<(int Id, ulong Bit)>> SetIndex = new(StringComparer.Ordinal);
    internal readonly List<(ulong Required, Hit Report)> Sets = new();
    public int RuleCount { get; }
    public SessionDefinitions(IReadOnlyList<Rule> rules)
    {
        if (rules.Count == 0) throw new ArgumentException("No rules loaded.");
        RuleCount = rules.Count;
        foreach (Rule rule in rules)
        {
            if (rule.Members.Any(s => s == "END") || rule.Edges.Any(e => e.Symbol == "END"))
                throw new ArgumentException("END is reserved for the session lifecycle.");
            if (rule.Members.Length != 0)
            {
                int id = Sets.Count, n = rule.Members.Length;
                Sets.Add((n == 64 ? ulong.MaxValue : (1UL << n)-1, new Hit(rule.Name, rule.SetReport)));
                for (int i = 0; i < n; i++) Add(SetIndex, rule.Members[i], (id, 1UL << i));
                continue;
            }
            var ids = new Dictionary<int, int>();
            int Map(int state)
            {
                if (ids.TryGetValue(state, out int mapped)) return mapped;
                mapped = Outgoing.Count;
                ids.Add(state, mapped); Outgoing.Add(null);
                return mapped;
            }
            Map(0);
            foreach (Edge e in rule.Edges)
            {
                int from = Map(e.From), to = Map(e.To);
                if (e.From == 0) Add(Starts, e.Symbol, to);
                else
                {
                    var index = Outgoing[from] ??= new(StringComparer.Ordinal);
                    Add(index, e.Symbol, to);
                }
            }
            foreach (var (state, symbol) in rule.Reports) Reports.Add(Map(state), new(rule.Name, symbol));
        }
    }
    private static void Add<T>(Dictionary<string,List<T>> index, string symbol, T value)
    {
        if (!index.TryGetValue(symbol, out var list)) index[symbol] = list = new();
        list.Add(value);
    }
}

sealed class SessionState
{
    // Zero remaining means the set already reported in this session. No repeat report.
    public Dictionary<int, ulong>? Remaining;
    public List<int>? Active;
}

sealed class SessionWorker(SessionDefinitions definitions)
{
    private readonly Dictionary<int, SessionState> sessions = new();
    // Reused scratch space; does not retain references to ended sessions.
    private readonly HashSet<int> reached = new();
    private readonly List<int> next = new();
    public long Process(SessionEvent ev, List<Hit>? output = null)
    {
        if (ev.IsEnd) { sessions.Remove(ev.SessionId); return 0; }
        if (!sessions.TryGetValue(ev.SessionId, out var session))
            sessions.Add(ev.SessionId, session = new());
        long hits = 0;
        void Emit(Hit hit) { hits++; output?.Add(hit); }
        reached.Clear(); next.Clear();
        void Follow(Dictionary<string, List<int>>? index, string label)
        {
            if (index is null || !index.TryGetValue(label, out var destinations)) return;
            foreach (int state in destinations)
            {
                if (!reached.Add(state)) continue;
                if (definitions.Reports.TryGetValue(state, out var hit)) Emit(hit);
                // A state with no outgoing transitions has no working state to retain.
                if (definitions.Outgoing[state] is not null) next.Add(state);
            }
        }
        Follow(definitions.Starts, ev.Symbol); Follow(definitions.Starts, "*");
        if (session.Active is not null)
            foreach (int state in session.Active)
            {
                var index = definitions.Outgoing[state];
                Follow(index, ev.Symbol); Follow(index, "*");
            }
        if (next.Count == 0) session.Active?.Clear();
        else
        {
            var active = session.Active ??= new();
            active.Clear(); active.AddRange(next);
        }
        if (definitions.SetIndex.TryGetValue(ev.Symbol, out var members))
        {
            var remaining = session.Remaining ??= new();
            foreach (var (id, bit) in members)
            {
                var definition = definitions.Sets[id];
                ulong before = remaining.TryGetValue(id, out var old) ? old : definition.Required;
                if (before == 0 || (before & bit) == 0) continue;
                ulong after = before & ~bit;
                remaining[id] = after;
                if (after == 0) Emit(definition.Report);
            }
        }
        return hits;
    }
    public SessionStats Stats() => new(sessions.Count,
        sessions.Values.Sum(s => (long)(s.Remaining?.Count ?? 0)),
        sessions.Values.Sum(s => (long)(s.Active?.Count ?? 0)));
    public void Reset() { sessions.Clear(); reached.Clear(); next.Clear(); }
}

sealed class SessionEngine
{
    private readonly SessionWorker[] workers;
    private readonly List<SessionEvent>[] queues;
    private readonly BlockCounts[] counts;
    private readonly ParallelOptions parallelOptions;
    public int WorkerCount => workers.Length;
    public int RuleCount { get; }
    public SessionEngine(IReadOnlyList<Rule> rules, int workerCount)
    {
        if (workerCount is < 1 or > 256) throw new ArgumentException("Workers must be 1..256.");
        var definitions = new SessionDefinitions(rules);
        RuleCount = definitions.RuleCount;
        workers = Enumerable.Range(0, workerCount).Select(_ => new SessionWorker(definitions)).ToArray();
        queues = Enumerable.Range(0, workerCount).Select(_ => new List<SessionEvent>()).ToArray();
        counts = new BlockCounts[workerCount];
        parallelOptions = new() { MaxDegreeOfParallelism = workerCount };
    }
    private int Owner(SessionEvent ev)
    {
        if (ev.SessionId < 0 || ev.Symbol is "*" or ":reset" || string.IsNullOrEmpty(ev.Symbol))
            throw new ArgumentException("Invalid session event (session ID must be nonnegative; * and :reset are reserved).");
        return ev.SessionId % workers.Length;
    }
    // Both public processing methods are called serially by the input producer.
    public Hit[] Process(SessionEvent ev)
    {
        var result = new List<Hit>();
        workers[Owner(ev)].Process(ev, result);
        return result.OrderBy(h => h.Rule, StringComparer.Ordinal).ThenBy(h => h.Symbol, StringComparer.Ordinal).ToArray();
    }
    public BlockCounts ProcessBlock(SessionEvent[] input, int offset, int count)
    {
        foreach (var q in queues) q.Clear();
        for (int i = offset; i < offset + count; i++) queues[Owner(input[i])].Add(input[i]);
        void Run(int w)
        {
            long symbols = 0, ends = 0, hits = 0;
            foreach (var ev in queues[w])
            {
                hits += workers[w].Process(ev);
                if (ev.IsEnd) ends++; else symbols++;
            }
            counts[w] = new(symbols, ends, hits);
        }
        if (workers.Length == 1) Run(0);
        else Parallel.For(0, workers.Length, parallelOptions, Run);
        var total = new BlockCounts();
        foreach (var c in counts) total += c;
        return total;
    }
    public SessionStats Stats()
    {
        long sessions = 0, sets = 0, states = 0;
        foreach (var worker in workers)
        {
            var s = worker.Stats(); sessions += s.Sessions; sets += s.TrackedSets; states += s.ActiveStates;
        }
        return new(sessions, sets, states);
    }
    public void Reset() { foreach (var worker in workers) worker.Reset(); foreach (var q in queues) q.Clear(); }
}
