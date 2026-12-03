
# Reps Benchmark Walkthrough

Companion to **Massively Parallel Tiny Brains — The Assemblage of Artificial Intelligence, A Two-Part Conclusion, Part II**.

This is a deliberately small CPU implementation of Reps written in C#. It demonstrates how a large population of independent recognizers, derived in principle from a variety of knowledge sources, can operate on the same stream of symbols. It is not a production CEP engine, a full implementation of the original Reps, or a GPU benchmark.

## 1. Setup

The source is in [`Reps_Benchmark/`](./Reps_Benchmark/) relative to this document. The project requires the .NET SDK, not just the .NET runtime. There are no external NuGet packages, special hardware, or full Visual Studio installation requirements.

1. Clone or download the [Assemblage of Artificial Intelligence repository](https://github.com/MapRock/assemblage-of-artificial-intelligence). If downloading a ZIP, extract it first.
2. In VS Code, open the `docs/reps/Reps_Benchmark` folder. A command-line terminal works just as well; the C# extension is optional for these examples.
3. Open the integrated terminal and verify your SDK:

   ```powershell
   dotnet --list-sdks
   ```

   If you don't have an SDK installed, see the [.NET download page](https://dotnet.microsoft.com/download). The project targets `net9.0`, which was the SDK available on the author's laptop. It uses C# 12-compatible language features. If you have .NET 8 or 10 instead, edit `Reps.csproj` to target `net8.0` or `net10.0`, respectively, using a supported SDK and matching runtime. These alternative targets have not been tested as part of the reported experiment.
4. From the project folder (the one containing `Reps.csproj`), build and run the bundled self-tests:

   ```powershell
   dotnet build -c Release
   dotnet run -c Release -- --self-test
   ```

   The first check covers overlapping sequences, sets, reset, branches, wildcards, loops, and the 306-rule example. The second compares block-mode counts with streaming-mode counts. The expected output begins with two `PASS:` messages if all checks succeed. The two author-reported performance runs completed successfully on .NET 9; a separate self-test transcript has not yet been recorded for this document.

## 2. Start with a small, intelligible example

```powershell
dotnet run -c Release -- examples/rules.txt 4 examples/symbols.txt
```

The arguments are the rule file, number of worker partitions, and input-symbol file. The latter is optional; omit it to enter symbols interactively. Supply one or more whitespace-separated symbols per line. Press Ctrl+C to exit an interactive run.

Here are three of the recognizers in the bundled rule file:

```text
sequence disk_problem storage_alert io_high latency_high timeout
set overload resource_alert cpu_high memory_high io_high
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

These are illustrative rules, not validated equipment diagnoses. The symbols can be arbitrary strings or semantic identifiers without whitespace; they are case-sensitive.

### Sequence

```text
sequence RULE_NAME OUTPUT_SYMBOL INPUT_1 INPUT_2 ...
```

`disk_problem` starts whenever it sees `io_high`, expects `latency_high` on the next symbol, then `timeout`. At that point it reports `storage_alert`. Unrelated intervening symbols break this particular path. Its start transition remains available, so another matching sequence can begin without reloading the rule.

### Unordered set

```text
set RULE_NAME OUTPUT_SYMBOL MEMBER_1 MEMBER_2 ...
```

`overload` requires all three specified conditions. They may arrive in any order, and unrelated symbols do not erase progress. Repeated occurrences of the same member don't count twice. On completion the set reports `resource_alert` and resets its mask. Members must be distinct; up to 64 are supported.

### Explicit NFA

```text
nfa RULE_NAME
edge FROM_STATE INPUT_SYMBOL TO_STATE
report STATE OUTPUT_SYMBOL
end
```

State IDs are nonnegative integers; state 0 is always available as a start. A transition consumes one input symbol. `*` on an edge accepts any ordinary symbol. A rule can have alternative transitions from a state, including several transitions labeled with the same symbol. A loop can return to the same state. Equivalent paths reaching the same state at the same input position merge, so a report state produces one record per input symbol even if multiple paths reach it. There are no epsilon transitions. `*` and `:reset` are reserved input tokens; `:reset` clears recognition state without resetting the input position. A `#` token starts a comment through the end of its line.

For the service rule:

```mermaid
flowchart LR
    S0((0)) -->|request| S1((1))
    S1 -->|slow| S1
    S1 -->|slow| S2((2))
    S2 -->|timeout| S3((3))
    S1 -->|rejected| S4((4))
    S3 --> R3[timeout_alert]
    S4 --> R4[rejection_alert]
```

On `request slow slow timeout`, the rule recognizes the timeout path. On `request rejected`, it recognizes the rejection path. Reporting is illustrated by the terminal labels, not extra consuming edges.

### Read the output

Each output record has four tab-separated fields:

```text
input_position    incoming_symbol    rule_name    output_symbol
```

The bundled `examples/symbols.txt` begins `wings noise beer pizza`, then `io_high latency_high timeout`, then `cpu_high memory_high`. Thus, based on the rule definitions, its first three reports should be:

```text
4    pizza        basket          party
7    timeout      disk_problem    storage_alert
9    memory_high  overload        resource_alert
```

Those reports are expected from inspection of the source and example input. The full example also demonstrates alternative paths, repeated-symbol overlap, supplied recognition symbols and reset. The final summary in normal mode includes input/output time and any time spent waiting for interactive input; don't use it as a pure engine-throughput measurement.

The example includes `higher_order`, a rule that recognizes `storage_alert resource_alert`. In the demo, the input file supplies these two symbols explicitly. **Automatic feedback of generated reports into the stream is not yet implemented.**

The larger example has 306 recognizers and an expected 308 recognition records:

```powershell
dotnet run -c Release -- examples/rules_306.txt 4 examples/symbols_306.txt
```

## 3. Run the sustained benchmark

The benchmark constructs all of its rules and input symbols in memory. No large data files are required.

```powershell
dotnet run -c Release -- --benchmark 50000 60 4 4096 1024
```

All six parameters after `--benchmark` are positional and optional. Omit trailing ones to use their defaults.

| Parameter | Default | Accepted range | Meaning |
|---|---:|---:|---|
| Rules | 50,000 | 1–2,000,000 | Number of recognizers to construct. |
| Seconds | 60 | 1–86,400 | Target duration of the measured run. |
| Workers | 4 | 1–256 | Partition count and maximum parallelism. The actual partition count cannot exceed the number of rules. |
| Alphabet | 4,096 | 16–1,000,000 | Number of distinct possible input symbols. |
| Block | 1,024 | 1–65,536 | Maximum symbols processed by each partition before synchronization. |
| Seed | 42 | 0–2,147,483,647 | Seed for reproducible synthetic data generation within the same runtime and configuration. |

Accepted parameter ranges are not guarantees that all combinations fit in available RAM or run efficiently. Start with the 50,000-rule run. The one-million-rule experiment used about 3.11 GB of managed memory, plus other runtime and process overhead. Two million rules could require substantially more memory. Check available RAM before attempting large populations. Ctrl+C requests cancellation after the current block during the timed run.

### Workload generation

`Benchmark.Generate` creates a vocabulary (`s0`, `s1`, ...), then generates each rule with a length of 3 to 16 symbols inclusive. For rule counts divisible by eight, the mixture is exactly 75% sequence NFAs, 12.5% branched NFAs, and 12.5% native sets. The branched NFAs contain an extra path accepting either the ordinary or an alternative second symbol. Sets choose distinct members.

The input buffer contains 262,144 symbols. Initially, symbols are sampled uniformly from the vocabulary. At every 32nd position with room remaining, a randomly selected rule's pattern is copied into the buffer, leaving random background symbols between planted patterns. The buffer is repeatedly presented to the engine; states persist across repetitions and blocks. Approximately two seconds of warm-up are followed by a reset and a restart of the input buffer before timing begins.

## 4. Interpret the output

Here is an actual excerpt from the author's one-million-rule experiment:

```text
Generating 1,000,000 rules; 4,096 symbols; seed 42...
875,000 NFAs (including branched NFAs), 125,000 native sets, 9,304,375 NFA states, 8,679,375 edges
8 partitions; 16 logical CPUs visible; block 1,024; setup 36.50s
Input: 262,144 pre-generated symbols, random noise + planted patterns; repeated continuously without resetting state.
Warming up for about 2 seconds...
Running (Ctrl+C to stop after current block)...
 seconds       symbols    symbols/sec     hits/sec    block ms    managed MB
     1.0        44,032         43,064      443,101       23.35        3107.6
     2.0        87,040         42,801      490,268       25.51        3111.7
    ...
Elapsed: 60.01s; symbols: 2,444,288; recognitions: 27,831,013
Throughput: 40,734 input symbols/sec; 463,807 recognitions/sec
Logical rule-symbol exposures: 2,444,288,000,000 (40,734,366,287/sec; not actual transition evaluations)
Maximum observed block processing time: 100.52 ms; block size: 1,024
Timing excludes generation/loading and warmup, includes progress printing; no individual report sorting or printing.
```

| Output field | Interpretation |
|---|---|
| NFAs | Ordinary sequence and branched automata. These are instantiated state/transition structures, not simulated counts. |
| Native sets | Unordered recognizers, tracked separately using bit masks. |
| NFA states / edges | Number of constructed automaton states / transitions, excluding native-set internals. |
| Partitions | Independent groups of recognizers scheduled by the .NET task-parallel runtime. Not one OS thread per rule or a promise of physical parallelism on every CPU. |
| Setup | Synthetic generation and loading, including counting the structures. Not part of the timed run. |
| Seconds | Elapsed time, rounded for display. Intervals are approximately one second but may differ. |
| Symbols | Cumulative number of incoming symbols since the timed run began. A symbol is counted once for the entire engine, not once per partition or rule. |
| Symbols/sec | Input throughput over the interval since the previous report. |
| Hits/sec | Completed recognition records per second over that same interval, including native-set reports. Not distinct rules or distinct business findings. |
| Block ms | Processing time of the last completed block; not the average, a percentile, or an end-to-end event latency. |
| Managed MB | Approximate allocated managed memory from `GC.GetTotalMemory(false)`, in decimal MB. Includes rule definitions retained by the benchmark; excludes unmanaged allocations and other process overhead. |
| Final throughput | Total symbols or recognitions divided by actual elapsed time, including periodic progress printing. |
| Logical rule-symbol exposures | Rule count multiplied by processed symbols. A logical coverage measure, not the number of physical transition evaluations or operations. |
| Maximum observed block processing time | Longest observed timed block, including its parallel synchronization overhead. |

Many recognizers can complete on a single symbol, hence hits/sec can exceed symbols/sec. The one-million-rule run averaged about 11.39 recognition records per input symbol. This reflects the particular synthetic workload and especially the potentially frequent completion of unordered sets, not 11 independent validated inferences per business event.

### Reproducing the initial results

| Configuration | 50,000 rules | 1,000,000 rules |
|---|---:|---:|
| Partitions | 4 | 8 |
| Seconds | 60.00 | 60.01 |
| Alphabet / block / seed | 4,096 / 1,024 / 42 | 4,096 / 1,024 / 42 |
| NFA states | 465,297 | 9,304,375 |
| Total symbols | 41,192,448 | 2,444,288 |
| Total recognitions | 24,467,608 | 27,831,013 |
| Symbols/sec | 686,535 | 40,734 |
| Recognitions/sec | 407,790 | 463,807 |
| Managed memory | ~165 MB | ~3,110 MB |

Run on December 3, 2026, on the author's laptop with 16 logical CPUs visible to .NET. No GPU was used. The exact CPU model, RAM capacity, power settings, and background load were not recorded in the supplied logs. These are two preliminary runs, not averages across repeated trials.

## 5. A brief code tour

| Source / component | Role |
|---|---|
| `Reps.csproj` | Defines the executable project and target framework. |
| `Program.cs`: top-level program | Selects normal, benchmark or self-test mode. Reads ordinary rules and symbols and prints recognition records. |
| `Rule`, `Edge`, `Hit` | In-memory rule definitions, labeled transitions and recognition records. |
| `RuleFile` | Parses the text rule format; expands sequence definitions into ordinary labeled transitions. |
| `Partition` | Owns each assigned automaton's states, transition indexes, report states, and set recognizers. |
| `SetRecognizer` | Tracks missing set members with a 64-bit mask. |
| `RepsEngine` | Loads rules round-robin across partitions and runs the partitions in parallel. |
| `Benchmark.cs`: `Generate`, `Run` | Generates synthetic rules and input, warms up, measures throughput and prints periodic statistics. |
| `SelfTest`, `Benchmark.Check` | Check examples and compare different execution modes and partition counts. Not an independent reference implementation. |

### The heart of the NFA engine

The following excerpt is from `Partition.ProcessSymbol` (in `Program.cs`):

```csharp
Hits.Clear(); reached.Clear(); next.Clear();
Follow(starts, symbol); Follow(starts, "*");
Follow(active, symbol); Follow(active, "*");
(active, next) = (next, active);
next.Clear();
if (setIndex.TryGetValue(symbol, out var members))
    foreach (var (set, bit) in members) set.Observe(bit, Hits);
```

`starts` indexes transitions out of always-available start states. `active` indexes transitions eligible because of the preceding input symbol. Both use symbol labels as keys, so a symbol is handled by looking up its matching transitions rather than scanning every rule. `Follow` merges equivalent reached states, records their reports, and indexes their outgoing transitions in `next`. Swapping `active` and `next` advances the automata without allowing the same input symbol to be consumed twice by the same path.

The set recognizer uses a different mechanism:

```csharp
remaining &= ~bit;
if (remaining == 0) { hits.Add(new(name, report)); Reset(); }
```

Each member maps to one bit. A set with 16 distinct members could require up to 65,536 subset states in an ordinary deterministic representation of arbitrary-order completion. Here it needs just a mask of which members are still missing. The symbol index also directs a set-member event only to the sets interested in that member.

### Parallel execution

`RepsEngine.ProcessSymbol` runs each partition on one input symbol, waits for all partitions, and returns sorted reports. `ProcessBlock` instead sends the same ordered span of symbols to each partition. Every partition retains its own state and counts its own hits; no cross-partition communication is needed for these independent rules. Only the resulting counts are aggregated. The block benchmark avoids the overhead of a parallel scheduling barrier per symbol, plus report sorting and delivery. A block size of 1 still uses the count-only block path, not the full report-returning normal mode.

## 6. Further experiments

These commands use the current benchmark without modifying the code. Results are not yet reported for these configurations.

### Population scaling, holding other parameters constant

```powershell
dotnet run -c Release -- --benchmark 10000 60 4 4096 1024
dotnet run -c Release -- --benchmark 50000 60 4 4096 1024
dotnet run -c Release -- --benchmark 200000 60 4 4096 1024
dotnet run -c Release -- --benchmark 1000000 60 4 4096 1024
```

The generated rules and planted patterns change with population. For a stricter scale experiment, add a fixed input generator and use the same input across all populations.

### Parallel scaling at a fixed population

```powershell
dotnet run -c Release -- --benchmark 200000 60 1 4096 1024
dotnet run -c Release -- --benchmark 200000 60 2 4096 1024
dotnet run -c Release -- --benchmark 200000 60 4 4096 1024
dotnet run -c Release -- --benchmark 200000 60 8 4096 1024
dotnet run -c Release -- --benchmark 200000 60 16 4096 1024
```

Warning: changing the partition count also changes the mix of rule types in individual partitions because of the generator/partition modulo interaction described below. This is not an isolated measure of parallel speedup until placement is controlled.

### Larger alphabet, smaller blocks, longer duration

```powershell
dotnet run -c Release -- --benchmark 200000 60 4 65536 1024
dotnet run -c Release -- --benchmark 50000 60 4 4096 1
dotnet run -c Release -- --benchmark 50000 60 4 4096 64
dotnet run -c Release -- --benchmark 50000 1800 4 4096 1024
```

A larger alphabet may improve symbol selectivity while changing the workload's hit density and index structure. A smaller block may better approximate the synchronization requirements of live feedback, but these tests still don't deliver reports downstream. A longer run can help investigate memory behavior and thermal effects. Record the CPU, RAM, OS, SDK, power mode, seed, configuration, and multiple trials before interpreting differences.

## 7. What this demonstrates — and what to investigate next

The program really does construct and execute a large population of independent stateful recognizers. It does not yet implement the entire architecture of Massively Parallel Tiny Brains. In particular:

- There is one shared symbol stream and one recognition context. Per-entity or per-process-instance state, event timestamps, temporal expiration, probabilistic weights, and typed variable bindings are not implemented.
- Recognition is deterministic given the configured rules and input, even when the automaton has nondeterministic paths. It is not a guarantee that the encoded rule is correct in the real world.
- Sets accumulate their members indefinitely until completion or explicit reset. They don't test that conditions hold simultaneously or refer to the same business object unless those constraints are supplied by the calling system.
- The benchmark counts report records; it does not route them as input to other recognizers, perform external calls, or measure end-to-end latency. Such feedback will require explicit scheduling, context, cycle handling and bounds.
- The generator selects the rule type using `i % 8`. The engine assigns a rule to partition `i % partitionCount`. With eight partitions, all sets occupy partition 0, all branched NFAs partition 1, and the six remaining partitions contain sequences. This can lead to uneven processing loads and must be controlled in future experiments.
- We need separate counts by recognizer type, actual matched transitions, active-state density, per-partition work and allocation measurements, and independent validation against a simple reference evaluator. We also need tests with deliberately skewed symbols, dense active paths, different branch and sequence lengths, and sustained live input rather than a repeated buffer.
- Compilers for suitable ML model fragments, Time Molecules, Prolog rules and knowledge graph patterns are future work. Preserve the originating model or graph segment, semantic identities, conditions, provenance, and any metadata needed to interpret reports correctly. Not all models or rules can be converted to finite-state recognizers without changing their semantics.

The point is not that every piece of intelligence should be an NFA. The point is that a sufficiently large population of very small and inexpensive pieces of intelligence can be continuously available, independently of the mechanisms that originally acquired them.

## Further reading

- [Reptile Intelligence: An AI Summer for CEP](https://eugeneasahara.com/2025/09/25/reptile-intelligence-an-ai-summer-for-cep/)
- [DMZ 2025 sample: NFA](https://eugeneasahara.com/2024/12/12/speaking-at-data-modeling-zone-2025-enterprise-intelligence-and-knowledge-structures/)
- [Prolog and ML Models — Part 4](https://eugeneasahara.com/2024/08/15/prolog-and-ml-models-prologs-role-in-the-llm-era-part-4/)
- [Web of Functions (Transformations)](https://eugeneasahara.com/2026/09/10/web-of-functions-transformations/)
- [An LLM's Cheat Sheet](https://eugeneasahara.com/2026/12/02/an-llms-cheat-sheet/)
- [The Assemblage of Artificial Intelligence](https://eugeneasahara.com/the-assemblage-of-artificial-intelligence/)
