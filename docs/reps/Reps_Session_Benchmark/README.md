# Reps Lite — C# demonstration

A small source-only CPU implementation of the Reps recognition engine. It is inspired by the original Reps code, not a drop-in replacement. No external NuGet packages, binaries, GPU, or full Visual Studio installation are required.

## Run in VS Code

Open this folder and use the integrated terminal. Check whether the .NET SDK is already installed:

```powershell
dotnet --list-sdks
```

The project targets .NET 9 (matching the SDK used for the original local demonstration). With .NET 8, change the target to `net8.0`; with .NET 10, change it to `net10.0` if needed. Use a supported SDK for publishing. No external packages are required.

```powershell
dotnet run -c Release -- examples/rules.txt 4 examples/symbols.txt
```

The arguments are rules file, maximum parallelism/partition count, and optional input file. Omit the last argument to type symbols interactively (Ctrl+C to exit). To run the larger example:

```powershell
dotnet run -c Release -- examples/rules_306.txt 4 examples/symbols_306.txt
```

The expected larger output is 308 recognition records. To run the bundled checks:

```powershell
dotnet run -c Release -- --self-test
```
**Verification status:** Successfully compiled and executed using .NET 9 on December 5, 2026. The session self-test passed all seven expected example reports and 2,139 randomized reference reports, including session isolation, END/reuse, sets, NFAs, wildcards, overlapping patterns, branching, loops, 64-member sets, and parallel block processing. Six subsequent performance experiments are documented in [Reps — Concurrent Recognition Across Independent Sessions](Reps_Session_Benchmark_2026-12-05.md).


## Rule format

Rules are whitespace-delimited; `#` starts a comment. Names are unique and symbols are case-sensitive.

```text
sequence disk_problem storage_alert io_high latency_high timeout
set basket party pizza beer wings
nfa service_problem
edge 0 request 1
edge 1 slow 1
edge 1 slow 2
edge 2 timeout 3
edge 1 rejected 4
report 3 timeout_alert
report 4 rejection_alert
end
```

A sequence matches contiguous input symbols. A set matches all its distinct members in any order, ignores unrelated symbols, and resets on completion. Each set supports up to 64 members. An explicit NFA starts at state 0 on every symbol; `*` matches any single symbol. Loops and nondeterministic branches are supported. A report is emitted once per reached reporting state per input symbol; equivalent paths merge. State 0 can be reached again, but it is always available anyway. There are no epsilon transitions. `:reset` clears all active states and unfinished sets without resetting the input position.

The output is tab-separated: input position, input symbol, rule name, recognition symbol. Reports are sorted for reproducibility. The elapsed time includes input/output and interactive waiting; it is not an isolated engine benchmark.

## Architecture

- `RuleFile` loads rules; sequence shorthand is compiled into ordinary NFA edges.
- `Partition` owns a group of rules, indexes starting and active transitions by symbol, and creates the next active index from reached states. It maintains an independent inverted index for native set recognition. No whole-population scan for each input symbol is necessary.
- `RepsEngine` partitions whole rules round-robin and uses `Parallel.ForEach`, as in the original Reps. The caller waits for each input symbol to finish before submitting the next one. The runtime may schedule fewer OS threads than the requested partition count. Use one partition to avoid parallel scheduling overhead on small workloads.
- `SelfTest` checks branching, wildcard, loops, overlapping sequences, sets, reset, and equal output with one or four requested partitions on the sample workload.

The original Reps also supports object IDs, time and symbol-count expiration, transition workers, value predicates, computed outputs, PMML, and other features. Those are omitted here for readability. This is not a behavior-compatible port: sequence matching uses strict next-symbol semantics; sets have a single accumulating instance per rule; no per-entity contexts or overlapping set windows exist. Recognitions can be reintroduced explicitly by a caller, but automatic feedback is intentionally absent. No GPU backend is supplied. This code is an illustrative, not optimized, implementation.


## Sustained performance experiment

Run the benchmark from the project directory:

```powershell
dotnet run -c Release -- --benchmark 50000 60 4 4096 1024
```

Positional parameters after `--benchmark`: rule count, duration in seconds, worker partitions, alphabet cardinality, symbols per block, random seed (optional, defaults to 42). With no parameters, the defaults are the same as the command above.

Each rule contains 3–16 symbols; the population includes ordered NFAs, branched NFAs and native unordered set recognizers. A reproducible 262,144-symbol input contains random background symbols and planted patterns, and is replayed continuously without resetting the engine between blocks or replays. The benchmark warms up the engine, resets once before timing, then runs for the specified duration (finishing its current block). It prints per-second progress and final throughput, total recognitions, maximum observed block processing time and managed heap usage (not process memory). No individual recognition records are printed or sorted. Generation/loading and warmup are excluded from the measured duration.

Try increasing to 100,000 rules for five minutes, depending on your RAM:

```powershell
dotnet run -c Release -- --benchmark 100000 300 4 4096 1024
```

Compare one worker and four workers, with identical seed and workload configuration:

```powershell
dotnet run -c Release -- --benchmark 50000 60 1 4096 1024
dotnet run -c Release -- --benchmark 50000 60 4 4096 1024
```

For a single-symbol dispatch test, use block size 1:

```powershell
dotnet run -c Release -- --benchmark 50000 60 4 4096 1
```

Block mode lets each independent partition consume a whole ordered block before synchronizing; this is correct for the current independent recognition semantics, with no automatic feedback. It counts recognition events but does not deliver them individually. It measures buffered throughput, not individual event-to-report latency. Block size 1 keeps the per-symbol barrier but still avoids report sorting/output. Ordinary streaming mode is unchanged. Do not confuse logical rule-symbol exposures (rules × symbols) with actual transitions evaluated; indexing avoids visiting unrelated rules. The synthetic workload is not a real enterprise stream, and its selectivity affects performance. Compare alphabet sizes as well as worker counts. Larger populations can require considerable RAM because the teaching implementation uses dictionaries and objects rather than compact arrays. Ctrl+C ends the timed run after its current block.

`--self-test` now also compares block counts with the ordinary streaming engine on a fixed generated workload. The new benchmark code and tests were statically reviewed but not compiled or run here; a .NET SDK is unavailable in the authoring environment.

---

# Session-aware Reps (next experiment)

This source-only .NET 9 project preserves the original commands and adds a second engine. Open `Reps_Session_Benchmark` in VS Code and use its integrated terminal. The existing `Reps.csproj` and original rule syntax are unchanged.

## Start here

```powershell
dotnet run -c Release -- --session-self-test
dotnet run -c Release -- --sessions examples/session_rules.txt 4 examples/session_events.txt
```

The demo should print seven recognition records (plus a header), exactly as in `examples/session_expected.tsv`, and end with zero live sessions. The self-test compares the exact reports with an independent raw-edge/set reference evaluator, then compares parallel block counts against the reference, including interleaving, duplicate items, ID reuse, branches, wildcards, loops, overlaps, and 64-member sets. The original `--self-test` remains available.

**Verification status:** the extension is source only and has not been compiled or executed in the authoring environment (no .NET SDK installed). The example output has been checked independently; run the C# self-test locally before interpreting performance. No benchmark results are claimed in advance.

## Input and semantics

Each input line is `SESSION_ID SYMBOL`, e.g. `101 flour`. Session IDs are nonnegative integers. A new session is created on the first ordinary event for that ID; `101 END` discards only session 101. A subsequent event with ID 101 starts a fresh session. END is case-sensitive and reserved; unknown ENDs are harmless. There is no separate START requirement. Symbols are case-sensitive, as in the original engine. `*` is a transition wildcard, not an input; `:reset` is reserved for the original engine.

- Native sets recognize all distinct required members (1–64) in any order, ignoring unrelated symbols. Unlike the old repeat-on-completion engine, a completed shopping-cart set reports **once per session** and remains satisfied until END. Duplicate arrivals don't count twice. No quantities or removals in this experiment.
- NFAs retain the original contiguous-sequence semantics, with start state 0 available on each input, branching, wildcard, and loops. Other sessions' events do not interrupt a sequence. A report occurs on reaching a designated reporting state, once per state per input; repeated completed procedures can report again in the same session. Use only terminal reporting states if only full procedure completion should report. This recognizes a modeled valid subsequence of the session's event stream, not proof of physical correctness or validation of the whole session. An unrelated symbol in the same session breaks a partial sequence unless the rule accepts it (e.g., explicit wildcard/loop).
- END is control flow, not an event consumed by rules. Reports aren't automatically reinjected. No temporal expiration, entity hierarchies, or quantities are added.

## Scale test

```powershell
dotnet run -c Release -- --session-benchmark 5000 15 4 20000 1024 100 32
dotnet run -c Release -- --session-benchmark 50000 60 4 200000 1024 1000 32
```

Positional arguments: rule count, seconds, worker count, alphabet cardinality, block size, concurrent session slots, items per session, optional random seed (42). The second command is also the default workload. Each rule uses 3–16 symbols; roughly half are sets, the remainder sequences and branching NFAs. The interleaved input is generated before timing, with planted matches and random items. Sessions independently end and reuse IDs. The buffer closes open lifecycles before repeating; its truncated final lifecycles may have fewer items. Progress reports actual live sessions, not just configured slots. Compare with a fixed seed and rule count while varying session count or worker count. Example:

```powershell
dotnet run -c Release -- --session-benchmark 50000 60 4 200000 1024 100 32
dotnet run -c Release -- --session-benchmark 50000 60 4 200000 1024 1000 32
dotnet run -c Release -- --session-benchmark 50000 60 4 200000 1024 3000 32
```

The benchmark counts items, END events and recognitions separately; reports item throughput, session endings/sec, sampled live-state sizes and approximate managed heap. It measures buffered throughput (not individual latency), and does not print each recognition. Input dispatch and progress sampling are included; generation, warm-up and final cleanup are excluded. Final cleanup explicitly ends every slot and checks zero live sessions and zero live state. Managed memory need not return exactly to the baseline because reusable worker scratch space and queues retain capacity. No claim of a production workload or of an instantaneous memory peak.

## What changed in the code

- `SessionEngine.cs`: one shared read-only compiled definition/index for all workers. Session IDs route to worker partitions, so a single worker owns all the mutable state of a given session. Each input block is demultiplexed by session ID; within each worker events retain arrival order. Independent workers run concurrently. No per-session full copy of the rules or all NFA states.
- `SessionWorker`: sets store only touched rule IDs and remaining masks (including a completed marker). NFAs use global symbol-indexed starts, then check symbol-indexed outgoing edges from the session's sparse list of active states. This differs from the original active-transition index; it avoids building a full symbol index per session. It does not scan every rule, but work grows with the number of active states and matches. Per-worker scratch space is reused.
- `SessionCommand.cs`: session CLI and human-readable input.
- `SessionTest.cs`: independent reference evaluator plus deterministic and randomized checks.
- `SessionBenchmark.cs`: sustained mixed workload, session churn, memory/state metrics.

The only architectural upgrade being explored is concurrent session-specific recognition. The original one-stream benchmark remains unchanged apart from a command dispatch at the entry point. Ordinary demo input is processed serially for deterministic individual reports; block benchmark mode processes independent worker queues in parallel. No GPU or automatic cascading of recognition outputs yet.
