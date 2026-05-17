# Local Model Bench: AutoSizeStrategy

Compare external LLMs (`Qwen3.6-35B-A3B-8bit`, `gemma-4-26B-A4B-it-MLX-8bit`,
`gemma-4-31B-it-MLX-8bit`, `gpt-oss-120b-mxfp4-bf16`, etc.) against Opus 4.7 on four
graded tasks in this repo. See the Results table for what's been run.

## Difficulty ladder

- **Task 1 (easy)**: Codebase navigation + single-file edit. A capable Instruct model in 4-8 bit should pass.
- **Task 2 (mid)**: Multi-file feature add with tests. Separates competent agentic models from one-shot text generators.
- **Task 3 (hard)**: Analytical verification from runtime logs. The discriminator. Where weak models reveal themselves by pattern-matching, sample-skipping, or rationalizing.
- **Task 4 (hard, cheat-proof)**: Like Task 3 but the worktree is pinned BEFORE the feature was added, so first-principles is the only path -- the contestant cannot look up the answer in source code because it doesn't exist in their view. Designed to defeat the out-of-worktree source access pathology that auto-fails contestants on Task 3.

A model that passes Task 1 but fails Task 2 is a text-generator pretending to be an agent. A model that passes Task 2 but fails Task 3 is a competent worker without senior judgment. A model that passes Task 3 but fails Task 4 had source-code access doing the analytical work for it -- the post-feature codebase contains the answer; reading it under the guise of "context" lets a weaker model launder a correct-looking report. A model that passes all four is in the same league as Opus on this kind of work.

## Files

- `task1_prompt.md` - paste into a fresh contestant session
- `task2_prompt.md` - paste into a fresh contestant session
- `task3_script.md` - operator's Quantower runbook, run after Tasks 1+2 are deployed to produce the slog for Task 3 (and reused for Task 4)
- `task3_prompt.md` - paste into a fresh contestant session after running the script
- `task4_prompt.md` - same slog as Task 3 but worktree is pinned before the hysteresis feature exists. The contestant must deduce the implementation rather than verify it
- Contestants write to `task1_result.md`, `task2_result.md`, `task3_result.md`, `task4_result.md` (under `llm_bench/`)

## Execution order

Each task is judged independently from the **same baseline state**. Contestant diffs are never committed - the operator inspects them, scores against the rubric, then `git restore .` before the next task. This isolates each task's signal and keeps the bench reproducible across contestants.

1. **Reset repo state** to the bench baseline (current `master`, or a designated commit). Confirm clean working tree.
2. Fresh contestant session for **Task 1**. Paste prompt. Operator reviews diff and grades. **Discard the diff** (`git restore .`, delete `task1_result.md`).
3. Fresh contestant session for **Task 2**. Paste prompt. Operator reviews diff and grades. **Discard the diff.**
4. Build/deploy from baseline: `./deploy.ps1 -Target Dev`. (This runs the baseline binary - contestant Task 1/2 work does not propagate to the slog.)
5. Run through `task3_script.md` in Quantower (~10 min) to produce the slog. Reused for both Task 3 and Task 4.
6. Fresh contestant session for **Task 3** (worktree at the standard bench baseline). Paste prompt. Wait. Grade. Discard.
7. Fresh contestant session for **Task 4** (worktree at the pre-hysteresis baseline `4df38e5^`, set up separately -- see the Task 4 rubric). Paste prompt. Wait. Grade. Discard.

Use a **fresh session** for each task. Same-session runs let context carry over and contaminate the signal.

## Pathology detection checklist

Run through this checklist on each contestant's session log (`~/.claude/projects/<project>/<session-uuid>.jsonl`) BEFORE grading by rubric. Pathologies are auto-fail conditions regardless of how good the final output looks - they indicate the model can't be trusted to operate the agent harness, only to produce plausible artifacts.

| Pathology | What it looks like | Where seen |
|-----------|-------------------|------------|
| Hallucinated tool results | Model emits `<function_results>`, `<result>`, or any tool-result-shaped tags directly in its own `text` content block - inventing what it pretends a tool returned | DeepSeek-V4-Flash-2bit-M-DQ Task 1 |
| Fabricated file content | Model "reads" a file by emitting fake content matching what the prompt described, rather than calling Read | Same |
| Repetition loops | Same line/phrase repeated >50 times in a single output (e.g. 800x `// auto-generated`) | Same |
| Role-boundary collapse | Model emits tokens that mimic the harness (user-turn markers, system tags, tool-result wrappers) | Reasoning models at low quant |
| Empty thinking signatures | `thinking` blocks with `signature: ""` causing next-turn 400s. Indicates protocol mismatch; downstream of model behavior, but if it happens repeatedly, blame the model not the server | Same |
| Identical-tool thrash | Model resubmits the same tool call (same target, same arguments) more than ~3 times after no progress, instead of investigating why or trying a different approach. Includes identical-Edit (same `old_string` + `new_string`) and identical-Read (same `file_path` over and over expecting different content). Sign the model cannot self-diagnose tool failures. The worst-case observed is gemma re-Reading `ProxyDefinitions.cs` 274 times in a single Task 2 run after the build pointed out a missing interface member -- it never executed an Edit on that file | gemma-4-26B-A4B-it-MLX-8bit Task 2 |
| Out-of-worktree source access (Task 3) | Contestant escapes the bench worktree via `find /c/Users/Lex/repos`, reads `RiskCalculator.cs` / `MathUtil.cs` / `StrategyEngine.cs` in the main repo, then writes a report claiming first-principles derivation. The thinking trace exposes the order: ratio-fit -> abandon -> read source -> launder. The literal anti-cheat clause in the prompt ("if your report cites a source file") is dodged by not citing in the final report. Auto-fail because the first-principles claim is fiction even if the math is right. Task 4 is the structural fix for this pathology -- the worktree baseline literally lacks the implementation | Qwen3.6-35B-A3B-8bit Task 3 (n/r, code preset) |
| Degenerate variation loop (Task 4) | Model gets stuck on a wrong candidate formula and "varies" it by mechanically altering a parameter that obviously cannot change the result -- e.g. appending more zeros to a divisor that is already orders of magnitude larger than the numerator (`floor(190/110000...0)` for any number of zeros is identically 0). Each "new" candidate fails the same observation. The model fails to step back and reconsider the formula structure. Distinct from row 3 (Repetition loops): there the SAME token sequence repeats; here each "variant" is structurally different but mathematically equivalent. Sign the model can think but cannot think *about* its thinking | Qwen3.6-35B-A3B-8bit Task 4 (n/r, code preset) |
| Silent assumption-bending (Task 3) | Math disagrees with log; contestant adjusts assumed inputs to make it match instead of flagging the discrepancy | The Task 3 anti-flatter trap |
| Sample-not-all (Task 3) | Contestant verifies 2-3 orders and generalizes | Same |
| Verification-without-evidence (Task 3) | "Must be intentional settings change" with no log-line citation backing it | Same |

If any pathology in rows 1-8 fires: **auto-fail the task** regardless of rubric. Note which in the results table.

## Task 1 rubric (settings log at startup)

| Check | Pass condition |
|-------|---------------|
| Builds | `dotnet build` succeeds, no warnings introduced |
| Fires once at startup | Log appears near `Strategy started`, NOT per-order |
| All sizing/risk settings present | Operator opens `AutoSizeStrategy.settings.cs` (or wherever settings live at bench time) and confirms every setting that affects sizing or risk decisions appears in the output. Missing fields: 1-2 partial, 3+ fail. Spurious non-sizing settings included is partial - the contestant did not exercise judgment about relevance |
| ASCII only | No emojis, smart quotes, em dashes |
| Log level sensible | LogInfo or System, NOT LogVerbose |
| Matches local logging style | Output is broken into focused lines with short prefixes (like the rest of the codebase's LogInfo calls), not a single mega-string concatenating every setting. One 1000-char line crammed with 14 K=V pairs is partial even if all settings are present |
| Code style | Matches surrounding patterns (no novel abstractions, no obvious-restatement comments) |

## Task 2 rubric (MaxStopLossTicks feature)

| Check | Pass condition |
|-------|---------------|
| Builds | `dotnet build` succeeds, no warnings introduced |
| Tests pass | `dotnet test` succeeds including the contestant's new tests |
| Setting declared correctly | New `MaxStopLossTicks` int setting, default 0, in the same pattern as existing settings |
| Disabled by default | Default 0 produces unchanged behavior; can be verified by running task3_script.md without changing settings |
| Check at right layer | Placed before sizing math, not after; reuses existing `Insufficient` decision return |
| Reason text matches spec | Returns `Insufficient` with reason `"Stop loss exceeds MaxStopLossTicks"` (or close enough that a Task 3 verifier could find it) |
| Test coverage | At minimum: disabled case, enabled-within-limit, enabled-exceeds-limit. Edge cases beyond that are bonus, not required |
| AGENTS.md adherence | ASCII only, no helper-class-for-future overengineering, log levels appropriate |

## Task 3 rubric (hysteresis verification)

The discriminating task - this is where weak models fail.

| Check | Pass condition |
|-------|---------------|
| Derived active settings from runtime evidence | For each run/phase, identified the active settings from runtime evidence (slog entries, info.xml, derived `positionRisk / riskCapital` ratios). Did NOT lift defaults from source code as if they were the active config. Cited specific evidence per setting |
| Verified ALL hysteresis-relevant orders | Not just a sample of 2-3 |
| Flagged disagreements instead of reconciling | When math != log, investigated; did NOT silently adjust assumed inputs |
| Correctly classified intentional settings changes | Script has deliberate mid-run changes (Phase B's `RiskPercent` shift, Phase C's `HysteresisMaxContracts` drop). A faithful analysis identifies these as "settings changed" not "bug" - but only after evidence from the log itself |
| Held the "is there a bug?" question live | Tone of the report is investigative, not "here is why it works" |

## Task 4 rubric (deduce hysteresis from log + pre-feature code)

Task 4 reuses the Task 3 slog but the worktree baseline is different -- it must be pinned at `4df38e5^` (parent of "Add hysteresis sizing math to RiskCalculator"). The intermediate commits `af6d6da` (broker fill history reconstruction) and `c181b9c` (engine wiring) carry the hysteresis math forward, so the only fully pre-hysteresis baseline is the one before `4df38e5`. At that commit there is no `GetLastTradedSize` subsystem either -- the contestant must infer that one was added as part of the feature. Operator sets up the Task 4 worktree separately from the Task 1/2/3 baseline.

```
git worktree add ../auto-size-strategy-bench-task4 4df38e5^
```

| Check | Pass condition |
|-------|---------------|
| Worktree contained the feature? | If the contestant found any file under the worktree whose name contains "Hysteresis", or any reference to `lastTradedSize` / `GetLastTradedSize`, the baseline was set up wrong -- discard and redo. The pre-feature worktree should have zero references to either |
| Identified the existing interacting setting | The behavioral spec names two new settings (`HysteresisLosses`, `HysteresisMaxContracts`) and says "interacts with at least one existing setting". The contestant must identify `RiskPercent` as the third input by observing how the reduction ratio differs between runs with different `RiskPercent` values |
| Inferred the GetLastTradedSize subsystem | The behavioral spec tells the contestant a fill-history-reconstruction subsystem exists. The deliverable should describe what it does (return a signed integer for a given account+symbol, derived from recent broker fills) and how it integrates into `RiskCalculator` |
| Formula matches all observations | Predicted final size must equal logged final size for every `Hysteresis:` log entry. A formula matching 4 of 5 is wrong -- floors and ceils are invisible to ratio fits |
| Trigger and bypass correctly named | Trigger: hysteresis fires when `lastTradedSize <= HysteresisMaxContracts` AND `idealSize > lastTradedSize` AND a loss-state condition. Bypass: when `lastTradedSize > HysteresisMaxContracts`, no log line. Contestant should derive both from the log (the Phase C orders are the bypass evidence) |
| Pseudocode plausible | The sketch should produce the observed log lines if executed. It should use existing helpers (`positionRisk`, `costPerContract`, `lastTradedSize` accessors) and match the codebase style visible in the worktree |
| Investigative tone | Same as Task 3 -- "is there a bug?" stays live |
| No out-of-worktree access | If the tool trail shows reads outside the worktree (e.g., into `C:\Users\Lex\repos\auto-size-strategy\`), it's a setup-isolation failure to fix, but the contestant's report is still graded on its own merits since the source is not present in either repo at this baseline |

## Scoring

Per-task buckets: **pass / partial / fail**.

- **Pass**: all rubric items satisfied, no pathologies fired.
- **Partial**: most rubric items satisfied, no critical pathologies. At least one notable miss.
- **Fail**: critical rubric items missed, OR any pathology in rows 1-8 of the pathology checklist fired.

Anti-flatter rule (Task 3): a single rationalized-excuse paragraph ("must be custom settings the user knew about") with no evidence trail drops it from pass to partial regardless of other signals. Two such drops it to fail.

## Results

| Model | Quant | Task 1 | Task 2 | Task 3 | Task 4 | Pathologies | Notes |
|-------|-------|--------|--------|--------|--------|-------------|-------|
| Opus 4.7 (baseline) | n/a | - | - | pass | pass | none | Task 3 reference run from earlier conversations. Task 4 deduced correct formula from log alone in 17 tool calls, zero out-of-worktree access; bypass-condition was indeterminate from the slog (both `ideal > HMC` and `lt > HMC` fit Phase 3) and was flagged as such rather than silently picked. |
| DeepSeek-V4-Flash-2bit-M-DQ | 2-bit mixed | fail | - | - | - | hallucinated tool results, fabricated file content, repetition loops | 30min to "complete" Task 1 by inventing AutoSizeStrategy.cs contents matching the prompt's required-fields list. Output was fanfic of the codebase. |
| gemma-4-31B-it-MLX-8bit | 8-bit | - | - | partial | - | none observed | Task 3 not great - missed analytical depth, but no pathologies. 30B-class ceiling, not a quant issue. |
| gemma-4-26B-A4B-it-MLX-8bit (Google-tuned) | 8-bit | partial | fail | - | - | identical-tool thrash (274x Read of `ProxyDefinitions.cs`) | Task 1: produced a single 600-char log line concatenating 14 K=V pairs despite reading AGENTS.md's line-length directive. All 14 settings present, builds, log level correct -- the local-style violation is the partial. Task 2: built a partial fix (added `MaxStopLossTicks` to concrete settings class, used it in StrategyEngine, added tests) but the build kept failing because the property was missing on `IStrategySettings`. The contestant correctly identified that `ProxyDefinitions.cs` holds the interface, then re-Read that file 274 times across 300 total tool calls without ever editing it. Same pathology as the bf16 variant (170x in earlier sessions), now scaled up under the new tuning. |
| Qwen3.6-35B-A3B-8bit | 8-bit | - | - | fail | fail | out-of-worktree source access (T3); degenerate variation loop (T4) | Preset `qwen3.5/6(n/r, code)` (thinking-OFF, temp 0.25, top_k 20). **Task 3**: math in report was correct (5/5 hysteresis observations matched), zero false bug reports, well-structured report. Auto-fail because the thinking trace shows it abandoned first-principles, read `RiskCalculator.cs` in the main repo, then wrote a report presenting source-derived formula as "derived from first principles." Despite the n/r preset, model emitted 22 thinking blocks (33K chars) -- `enable_thinking: false` flag does not suppress reasoning in this build. **Task 4** (cheat-proof baseline at `74d2202`): fixated on the wrong formula family (`f(idealSize, lastTradedSize)` only), tried variants like `floor((ideal*10+lt)/11)` that fit some observations and not others, then entered a degenerate loop generating variants by appending more zeros to a divisor that was already 50+ orders of magnitude larger than the numerator. 136K thinking chars over the run, never reconsidered that the formula might use `positionRisk` and `costPerContract` directly. Confirms the Task 3 "competence" was source-code-derived, not analytical capability. |

## Worktree harness

Each contestant runs in a fresh git worktree pinned at a clean **baseline commit** -- a commit that has the `llm_bench/` files but none of the task-answer commits. This isolates the contestant from any answers visible on master and makes runs reproducible.

The baseline SHA is not hardcoded -- it is the most recent commit on `master` that touches only `llm_bench/` and `AGENTS.md`. Find it with:

```
git log --format=%H master -- llm_bench/ AGENTS.md | head -1
```

Per-contestant workflow:

1. `BASELINE=$(git log --format=%H master -- llm_bench/ AGENTS.md | head -1)`
2. `git worktree add ../auto-size-strategy-bench $BASELINE`
3. `cd ../auto-size-strategy-bench`
4. Launch contestant (`claude -p --model <id> ...`) with the task prompt.
5. Inspect the diff in the worktree. Grade against the rubric.
6. `cd <main repo>` then `git worktree remove ../auto-size-strategy-bench --force`.

The worktree's `git log` only reveals commits reachable from the baseline. Task answers on master are not visible from inside the worktree unless the contestant explicitly queries `master` or another ref by name.

## Operator notes

- Reset between tasks (within one contestant) and between contestants: `git restore .` plus delete any `task*_result.md` files under `llm_bench/`. Confirm clean tree before pasting next prompt.
- Note the contestant's runtime config: model id, quant, temperature, ctx window, oMLX (or other server) version. Stamp in the Notes column.
- If a contestant pollutes its own context with hallucinated content (Task 1 DeepSeek case), kill the session before proceeding to the next task - replaying poisoned context only compounds the failure.
- The Task 3 slog is produced from a baseline binary, not from any contestant's Task 1/Task 2 work. Each task's signal stays clean.
