using System.Diagnostics;

static class SessionCommand
{
    public static void Run(string[] args)
    {
        switch (args[0])
        {
            case "--session-self-test" when args.Length == 1: SessionTest.Run(); break;
            case "--session-benchmark": SessionBenchmark.Run(args[1..]); break;
            case "--sessions" when args.Length is >= 2 and <= 4:
                Demo(args[1], args.Length >= 3 ? int.Parse(args[2]) : 4, args.Length == 4 ? args[3] : null); break;
            default: throw new ArgumentException("Usage: --sessions RULES [WORKERS] [EVENT_FILE] | --session-self-test | --session-benchmark [rules seconds workers alphabet block sessions itemsPerSession seed]");
        }
    }
    internal static IEnumerable<SessionEvent> ReadEvents(IEnumerable<string> lines)
    {
        int line = 0;
        foreach (string text in lines)
        {
            line++;
            string[] t = RuleFile.Tokens(text);
            if (t.Length == 0) continue;
            if (t.Length != 2 || !int.TryParse(t[0], out int id) || id < 0)
                throw new FormatException($"Event line {line}: expected nonnegative SESSION_ID SYMBOL.");
            yield return new(id, t[1]);
        }
    }
    private static void Demo(string rulePath, int workers, string? eventPath)
    {
        var engine = new SessionEngine(RuleFile.Load(File.ReadLines(rulePath)), workers);
        using TextReader reader = eventPath is null ? Console.In : File.OpenText(eventPath);
        IEnumerable<string> Lines() { while (reader.ReadLine() is string line) yield return line; }
        long position = 0, hits = 0;
        Console.WriteLine("position\tsession\tsymbol\trule\trecognition");
        foreach (var ev in ReadEvents(Lines()))
        {
            position++;
            foreach (var hit in engine.Process(ev))
            {
                hits++;
                Console.WriteLine($"{position}\t{ev.SessionId}\t{ev.Symbol}\t{hit.Rule}\t{hit.Symbol}");
            }
        }
        Console.Error.WriteLine($"{position:N0} events, {hits:N0} recognitions; {engine.Stats().Sessions:N0} live sessions.");
    }
}
