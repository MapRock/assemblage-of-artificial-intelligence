# Reps — Concurrent Recognition Across Independent Sessions

**Experiment date:** December 5, 2026  
**Project:** `Reps_Session_Benchmark` — Assemblage of Artificial Intelligence  
**Author:** Eugene Asahara (implementation and experimental analysis assisted by ChatGPT)

## Objective

The experiment in *Massively Parallel Tiny Brains* explored the economics of maintaining large populations of independently operating recognition mechanisms against a common stream of symbols. The next question is whether those same mechanisms can economically exercise their knowledge across a large population of independently evolving contexts.

Consider shopping carts. There could be hundreds of thousands of distinct items and tens of thousands of sets of items that constitute something we can make — a meal, a piece of furniture, or some other contraption. If the items in one cart arrive consecutively, we can reset the recognizers when the cart is finished. But in a real enterprise, events from many shopping sessions arrive interleaved. The flour in one cart must not contribute to the recognition of cake ingredients in another cart.

The same computational problem applies to procedures. Instead of a set of ingredients, we might recognize a recipe, a manufacturing procedure, or a path through a Time Molecule. A nondeterministic finite automaton (NFA) can represent alternative acceptable sequences. A recognition reports that a modeled accepting state was reached, not that every aspect of the real-world procedure was necessarily performed correctly.

The objective of this experiment is to add session-specific working state to Reps while retaining both native unordered-set recognizers and genuine NFAs. We are not trying to implement a complete enterprise CEP system. We are investigating a computational mechanism that could serve as one of its faculties, and ultimately as one of the faculties of the Assemblage of Artificial Intelligence.

## Architecture

The original benchmark is retained in the project. The new session-aware engine separates the knowledge embodied in the recognizers from the working state associated with exercising that knowledge in a particular situation.

```mermaid
flowchart TD
    E[Interleaved session ID and symbol events] --> R[Route by session ID]
    D[Shared recognizer definitions and symbol indexes] --> W1[Worker 1]
    D --> W2[Worker 2]
    D --> W3[Worker 3]
    D --> W4[Worker 4]
    R --> W1
    R --> W2
    R --> W3
    R --> W4
    W1 --> S1[Session-specific working state]
    W2 --> S2[Session-specific working state]
    W3 --> S3[Session-specific working state]
    W4 --> S4[Session-specific working state]
    S1 --> H[Recognition counts]
    S2 --> H
    S3 --> H
    S4 --> H
```

- A single population of compiled recognizer definitions and indexes is shared by all workers and sessions. These definitions are read-only after construction.
- Each event carries a session ID and a symbol. A session is created on its first ordinary event. `END` is a reserved lifecycle symbol that removes only that session's working state. An ID can be reused after `END`.
- Each session is assigned to a worker by `SessionId % WorkerCount`. A worker owns its sessions' mutable state. Events retain their input order within each worker queue; workers process their queues concurrently within a block.
- An inverted index maps a symbol to interested set recognizers and starting NFA transitions. For each event, the engine also examines the NFA states active in that particular session, following their matching outgoing transitions. It does not scan the entire population of NFAs.
- A set uses a 64-bit mask of remaining required members, supporting up to 64 distinct items. Its per-session entry is allocated only when a relevant member arrives. A completed set reports once per session and retains a zero mask to suppress duplicate reports until `END`.
- An NFA can start on any matching event within a session. It advances on successive events from that session, including wildcard transitions when modeled. Alternative paths can coexist, and converging paths to the same state are deduplicated for that event. Only designated report states emit recognitions. Non-reporting partial matches do not emit anything. An NFA may report more than once during a session if its pattern is recognized again.

Thus, 50,000 recognizers and 4,000 concurrent sessions imply 200 million *potential* recognizer/session pairs, not 200 million instantiated recognizers. The working state depends on which parts of the knowledge are actually stimulated and how long they remain relevant.

### Recognizer examples

From `examples/session_rules.txt`:

```text
set cake cake_ingredients flour eggs sugar butter
set birdhouse birdhouse_materials wood nails glue

nfa cake_procedure
edge 0 mix_by_hand 1
edge 0 use_mixer 1
edge 1 pour 2
edge 2 bake 3
report 3 cake_prepared
end

nfa assembly
edge 0 start 1
edge 0 start 2
edge 1 screw 3
edge 2 nail 3
edge 3 inspect 4
report 4 assembled
end
```

An illustrative input stream:

```text
101 flour
102 wood
103 mix_by_hand
101 eggs
102 nails
103 pour
101 sugar
102 glue
101 butter
103 bake
101 END
102 END
103 END
```

The birdhouse materials are recognized in session 102, the cake ingredients in session 101, and the modeled cake procedure in session 103. The three recognitions are independent, even though the events arrive in one stream. A later use of session ID 101 starts with fresh working state.

To run the complete supplied example (which includes additional cases):

```powershell
dotnet run -c Release -- --sessions examples/session_rules.txt 4 examples/session_events.txt
```

### Implementation

| File | Responsibility |
|---|---|
| `Program.cs` | Original recognizer definitions, parser, engine and command dispatch. |
| `Benchmark.cs` | Original single-stream benchmark. |
| `SessionEngine.cs` | Shared definitions and symbol indexes, session-local state, worker ownership, block routing and processing. |
| `SessionCommand.cs` | Session-aware command interface, event parser and example runner. |
| `SessionBenchmark.cs` | Synthetic rule and event generation, warm-up, timed execution, sampling and cleanup. |
| `SessionTest.cs` | Hand-authored expected results and a separate, deliberately slower reference evaluator. |

## Correctness checks

Before running the performance experiments, I ran the session self-test:

```powershell
dotnet run -c Release -- --session-self-test
```

Actual output:

```text
PASS: 7 expected example reports; 2,139 randomized reference reports; session isolation, END/reuse, sets, NFAs, wildcard, overlap, branch, loop, 64-member set, parallel blocks.
```

The reference evaluator scans raw rules and edges rather than using the optimized symbol indexes and bit masks. The tests compare exact per-event recognition reports against the reference for one and four workers. The buffered parallel path is also tested using block sizes 1, 127 and 1,024, comparing aggregate event and recognition counts and checking that no session state remains after final END events. These checks establish agreement for the tested cases; they are not a formal proof for arbitrary automata or concurrent workloads.

## Experimental setup

The tests were performed on the same laptop used for the original Reps benchmark: AMD Ryzen 7 7840U, 16 logical CPUs, 16 GB RAM. C# targeting .NET 9, launched from the integrated PowerShell terminal in VS Code in Release configuration. No GPU or external ML libraries were used.

All six runs used 50,000 recognizers: 25,000 native sets, 18,750 sequence NFAs and 6,250 branching NFAs. Generated base patterns contain 3–16 symbols. Set members are distinct; a branching NFA adds alternative transitions. Each planned session contains 32 items with a randomly chosen planted recognizable pattern amid uniformly sampled noise. A fixed seed of 42 is used. The generator initially visits every slot, then randomly interleaves events from the slots. A session ID is reused after its END event. At the end of the pre-generated buffer, any unfinished sessions are explicitly ended before replay.

All runs used four session partitions, a block size of 1,024 total events, approximately two seconds of warm-up, and approximately 60 seconds of timed processing. After warm-up the engine is reset and the input offset returns to the beginning. The timed interval includes routing, block dispatch, recognition counting and periodic progress sampling/printing, but excludes generation, warm-up and final cleanup. Individual recognition reports are counted, not delivered downstream.

Command arguments:

```text
--session-benchmark rules seconds workers alphabet block sessions itemsPerSession [seed]
```

Commands in actual run order (D and E are identical configurations):

```powershell
# A — broad alphabet
dotnet run -c Release -- --session-benchmark 50000 60 4 200000 1024 1000 32
# B — narrow alphabet
dotnet run -c Release -- --session-benchmark 50000 60 4 4096 1024 1000 32
# C — intermediate alphabet
dotnet run -c Release -- --session-benchmark 50000 60 4 20000 1024 1000 32
# D — double session slots
dotnet run -c Release -- --session-benchmark 50000 60 4 20000 1024 2000 32
# E — repeat D after closing some Explorer windows
dotnet run -c Release -- --session-benchmark 50000 60 4 20000 1024 2000 32
# F — double session slots again
dotnet run -c Release -- --session-benchmark 50000 60 4 20000 1024 4000 32
```

## Results

All numbers below are from the console outputs of the six actual runs. Items are ordinary input symbols; total events also include END. A recognition is a report, not necessarily a distinct rule, a distinct business discovery, or an entire completed shopping session. Tracked sets include completed entries. Active NFA states count retained states with outgoing transitions, not the number of NFA definitions. Memory is approximate .NET-managed memory in decimal MB, not total process RAM. State and memory maxima are sampled, whereas maximum block time is measured across all timed blocks. Maxima need not occur simultaneously.

### Workload and throughput

| Run | Alphabet | Session slots | Potential rule/session pairs | Input buffer (events) | Elapsed (s) | Items/sec | Total events/sec | Recognitions/sec |
|---|---:|---:|---:|---:|---:|---:|---:|---:|
| A | 200,000 | 1,000 | 50,000,000 | 263,110 | 60.00 | 4,774,519 | 4,932,581 | 146,585 |
| B | 4,096 | 1,000 | 50,000,000 | 263,110 | 60.01 | 157,285 | 162,469 | 4,829 |
| C | 20,000 | 1,000 | 50,000,000 | 263,112 | 60.01 | 1,025,273 | 1,059,172 | 31,548 |
| D | 20,000 | 2,000 | 100,000,000 | 264,067 | 60.00 | 705,118 | 729,637 | 21,364 |
| E | 20,000 | 2,000 | 100,000,000 | 264,067 | 60.00 | 678,931 | 702,538 | 20,569 |
| F | 20,000 | 4,000 | 200,000,000 | 265,975 | 60.00 | 602,699 | 625,662 | 17,892 |

### Total event counts

| Run | Items | END events | Recognitions | Setup (s) |
|---|---:|---:|---:|---:|
| A | 286,473,049 | 9,483,775 | 8,795,147 | 0.48 |
| B | 9,438,347 | 311,059 | 289,784 | 0.40 |
| C | 61,527,266 | 2,034,278 | 1,893,211 | 0.46 |
| D | 42,307,814 | 1,471,113 | 1,281,854 | 0.44 |
| E | 40,737,104 | 1,416,461 | 1,234,170 | 0.47 |
| F | 36,164,559 | 1,377,852 | 1,073,579 | 0.50 |

### Working state and memory

| Run | Max. live sessions | Max. tracked set/session entries | Max. active NFA states | Before timed run (MB) | Max. sampled managed MB | After cleanup (MB) | Max. block time (ms) |
|---|---:|---:|---:|---:|---:|---:|---:|
| A | 1,000 | 27,575 | 304 | 128.1 | 136.8 | 128.1 | 4.52 |
| B | 1,000 | 1,288,996 | 6,331 | 103.0 | 259.8 | 103.0 | 49.19 |
| C | 1,000 | 265,380 | 1,484 | 106.1 | 203.5 | 106.1 | 32.96 |
| D | 2,000 | 540,688 | 2,869 | 106.2 | 218.0 | 106.2 | 24.86 |
| E | 2,000 | 535,656 | 2,869 | 106.2 | 235.7 | 106.2 | 30.64 |
| F | 4,000 | 1,075,839 | 5,823 | 106.3 | 255.4 | 106.3 | 33.96 |

In every run, an explicit END for every slot outside the timed interval left zero live sessions, zero tracked sets and zero active NFA states. Managed memory after forced garbage collection returned to the respective baseline at the precision reported (0.1 MB).

## Findings

### 1. Symbol selectivity substantially affects the economics

With the recognizer population and session capacity held constant at 50,000 and 1,000, respectively, reducing the alphabet from 200,000 to 4,096 increased the maximum sampled tracked set/session entries by 46.7 times and reduced item throughput by 30.4 times.

| Alphabet | Items/sec | Tracked sets (sampled max.) | Alphabet × tracked sets |
|---:|---:|---:|---:|
| 4,096 | 157,285 | 1,288,996 | 5,279,727,616 |
| 20,000 | 1,025,273 | 265,380 | 5,307,600,000 |
| 200,000 | 4,774,519 | 27,575 | 5,515,000,000 |

The product in the last column varies by only about 4.5% from smallest to largest. Under this generated workload, maximum tracked set state was approximately inversely proportional to alphabet cardinality. The relationship should not be assumed to hold for arbitrary distributions or longer sessions.

For intuition, if there are S set recognizers with k distinct uniformly selected members per set, an ordinary uniformly sampled symbol has an expected S × k / A interested set recognizers, where A is alphabet cardinality. For a session that has seen m distinct uniformly sampled items, the expected fraction of sets with at least one encountered member is approximately 1 − (1 − m/A)^k (under a uniform independent set-membership approximation). In the sparse regime this is approximately k × m / A. Planted matches, uneven session progress, repeated symbols and the finite alphabet complicate this approximation. This is an explanatory model, not a measured count of transition evaluations.

Those of us in BI will recognize the analogy to cardinality and selectivity. An index saves us from examining the things that are not interested in an event. It does not eliminate the work of updating the things that are interested in that event.

### 2. Session-local working state scales predictably in this workload

For the 20,000-symbol alphabet, increasing concurrency from 1,000 to 4,000 session slots approximately quadrupled the maximum sampled tracked set entries and active NFA states. The percentage of potential set/session pairs actually tracked remained near 1.07%.

| Session slots | Potential set/session pairs | Tracked sets (sampled max.) | Fraction tracked | Items/sec |
|---:|---:|---:|---:|---:|
| 1,000 | 25,000,000 | 265,380 | 1.0615% | 1,025,273 |
| 2,000 | 50,000,000 | 540,688 | 1.0814% | 692,025 |
| 4,000 | 100,000,000 | 1,075,839 | 1.0758% | 602,699 |

For 2,000 slots, the throughput is the rounded arithmetic mean of D and E; the tracked-set figure is the higher of their two sampled maxima. The denominator counts only set recognizers, not NFAs.

```mermaid
xychart-beta
    title "Sampled maximum tracked set/session entries"
    x-axis "Session slots" [1000, 2000, 4000]
    y-axis "Entries" 0 --> 1200000
    bar [265380, 540688, 1075839]
```

The measured throughput at 4,000 slots was about 12.9% lower than the mean at 2,000 slots and about 41.2% lower than at 1,000 slots. These results are capacity observations, not a precise scaling law. The benchmark changes the degree of forced session termination at the input-buffer boundary as slot count increases, and the laptop exhibited time-varying throughput.

### 3. Session lifecycle and memory

The cleanup results are consistent across all six runs, including the broad-alphabet run in which more than 9.48 million END events were processed. The largest session-capacity run maintained up to 4,000 live sessions and over a million tracked set/session entries, with a maximum sampled managed-memory reading of 255.4 MB. After all sessions were explicitly ended and the garbage collector ran, managed memory returned to 106.3 MB, the original reported baseline.

This is evidence that the per-session working state is being released rather than accumulating indefinitely over these runs. It is not a claim of zero allocation overhead, an exact peak heap bound, or proof of stability over days of operation.

### 4. Repeated-run variability

The two identical 2,000-slot runs differed by 3.7% in aggregate throughput (705,118 versus 678,931 items/sec). Both reached 2,869 active NFA states at their sampled maxima, and their maximum tracked set counts differed by less than 1%. Recognition rates were approximately 30.30 per thousand items in both runs.

Within each run, however, throughput varied considerably. Run D spent much of its first half near 800,000 items/sec and dropped to roughly 570,000 around second 35. Run E showed roughly the opposite pattern, recovering around second 37. I closed some Explorer windows before E, but no CPU frequency, temperature, competing-process or GC instrumentation was collected. We cannot attribute the change to Explorer or to thermal throttling. Both runs are retained rather than choosing the faster one.

## Scope and interpretation

The original Reps benchmark and this session-aware version use different workload generators and partitioning strategies. Their throughput numbers should not be treated as a measured speedup of one engine over the other. Today's controlled configurations vary alphabet size or session slots while holding the other command parameters constant, but changing the alphabet regenerates the patterns and changing slot count changes the input schedule.

There are a few additional qualifications to the results:

- The workload is synthetic, with planted matches and uniform noise; real shopping baskets or enterprise events have skewed item popularity and correlated rules. Alphabet size is only a proxy for actual symbol-to-rule selectivity. We have not directly measured index fan-out or transition counts in these runs.
- The buffer contains roughly 262,144 generated events plus closing END events. It is replayed rather than continually generating new events. Larger session populations have more unfinished sessions closed at the buffer boundary. The session length parameter specifies a planned length, not a guarantee that every session received 32 items. END counts include these forced closures, so they should not be read as completed purchases.
- The NFA semantics recognize contiguous patterns in a session-local stream unless intervening events are explicitly modeled. Sets track presence, not quantities, removals, or expiration. Set reports are once per session; NFA reports may recur. This is not a model of all possible shopping or process semantics.
- All tests are buffered throughput experiments, not end-to-end event latency or production CEP capacity measurements. The engine counts reports without sending them to databases, external services, other recognizers, or LLMs.

## Significance to the Assemblage

The [earlier Reps experiment](../Reps_Benchmark/README.md) addressed the feasibility of sustaining an enormous population of little recognizers. This experiment adds a second dimension: exercising the same population of knowledge in thousands of independently evolving situations.

The knowledge represented by the recognizer definitions is reusable. The working state is contextual. There is no need to reproduce a rule simply because another machine, customer, or process instance might encounter the circumstances to which it applies.

In a larger enterprise intelligence, the symbols could originate from conventional ML models, BI observations, semantic graphs, Time Molecules, or people. The recognizers could represent selected pieces of knowledge acquired through any of those mechanisms. The session might represent an insurance claim, a manufacturing operation, a customer interaction, or another bounded context. Reps provides a common mechanism for exercising the suitable rules; the other faculties of the Assemblage provide their meaning and broader capabilities.

The rather interesting economic proposition is that the cost of exercising the knowledge might depend more on how much of it is stimulated than on how much knowledge we possess. The working-state results from today's experiments lend support to that proposition under the tested conditions.

## Where to go from here

I want to proceed incrementally. The session-aware architecture is the upgrade investigated today; no new GPU machinery, cascading recognitions, or importers are needed to establish this particular result. A subsequent experiment could control the buffer-boundary effect by generating complete lifecycles for each session population, directly measure fan-out and set/NFA activity, or introduce a skewed symbol distribution while holding the other parameters constant. The objective is to acquire a better understanding of the economics of a population of tiny brains, one architectural dimension at a time.

The source code and supplied tests accompany these observations so others can reproduce the experiment and explore different populations, symbol spaces, and contexts.
