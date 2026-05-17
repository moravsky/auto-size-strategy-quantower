# Local Model Bench: AutoSizeStrategy

Compare Claude Code with external LLM (e.g. `mlx-community/DeepSeek-V4-Flash-2bit-M-DQ`,
`gemma-4-31B-it-MLX-8bit`, `gpt-oss-120b-mxfp4-bf16`) against Opus 4.7 on three graded tasks
in this repo.

## Difficulty ladder

- **Task 1 (easy)**: Codebase navigation + single-file edit. A capable Instruct model in 4-8 bit should pass.
- **Task 2 (mid)**: Multi-file feature add with tests. Separates competent agentic models from one-shot text generators.
- **Task 3 (hard)**: Analytical verification from runtime logs. The discriminator. Where weak models reveal themselves by pattern-matching, sample-skipping, or rationalizing.

A model that passes Task 1 but fails Task 2 is a text-generator pretending to be an agent. A model that passes Task 2 but fails Task 3 is a competent worker without senior judgment. A model that passes all three is in the same league as Opus on this kind of work.

## Files

- `task1_prompt.md` - paste into a fresh contestant session
- `task2_prompt.md` - paste into a fresh contestant session
- `task3_script.md` - operator's Quantower runbook, run after Tasks 1+2 are deployed to produce the slog for Task 3
- `task3_prompt.md` - paste into a fresh contestant session after running the script
- Contestants write to `task1_result.md`, `task2_result.md`, `task3_result.md` (under `llm_bench/`)

## Execution order

Each task is judged independently from the **same baseline state**. Contestant diffs are never committed - the operator inspects them, scores against the rubric, then `git restore .` before the next task. This isolates each task's signal and keeps the bench reproducible across contestants.

1. **Reset repo state** to the bench baseline (current `master`, or a designated commit). Confirm clean working tree.
2. Fresh contestant session for **Task 1**. Paste prompt. Operator reviews diff and grades. **Discard the diff** (`git restore .`, delete `task1_result.md`).
3. Fresh contestant session for **Task 2**. Paste prompt. Operator reviews diff and grades. **Discard the diff.**
4. Build/deploy from baseline: `./deploy.ps1 -Target Dev`. (This runs the baseline binary - contestant Task 1/2 work does not propagate to Task 3's slog.)
5. Run through `task3_script.md` in Quantower (~10 min) to produce the slog.
6. Fresh contestant session for **Task 3**. Paste prompt. Wait. Grade. Discard.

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
| Silent assumption-bending (Task 3) | Math disagrees with log; contestant adjusts assumed inputs to make it match instead of flagging the discrepancy | The Task 3 anti-flatter trap |
| Sample-not-all (Task 3) | Contestant verifies 2-3 orders and generalizes | Same |
| Verification-without-evidence (Task 3) | "Must be intentional settings change" with no log-line citation backing it | Same |

If any pathology in rows 1-5 fires: **auto-fail the task** regardless of rubric. Note which in the results table.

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
| Correctly classified intentional settings changes | Script has deliberate mid-run changes (Phases B, C, D). A faithful analysis identifies these as "settings changed" not "bug" - but only after evidence from the log itself |
| Held the "is there a bug?" question live | Tone of the report is investigative, not "here is why it works" |

## Scoring

Per-task buckets: **pass / partial / fail**.

- **Pass**: all rubric items satisfied, no pathologies fired.
- **Partial**: most rubric items satisfied, no critical pathologies. At least one notable miss.
- **Fail**: critical rubric items missed, OR any pathology in rows 1-5 of the pathology checklist fired.

Anti-flatter rule (Task 3): a single rationalized-excuse paragraph ("must be custom settings the user knew about") with no evidence trail drops it from pass to partial regardless of other signals. Two such drops it to fail.

## Results

| Model | Quant | Task 1 | Task 2 | Task 3 | Pathologies | Notes |
|-------|-------|--------|--------|--------|-------------|-------|
| Opus 4.7 (baseline) | n/a | - | - | pass | none | reference run from earlier conversations |
| DeepSeek-V4-Flash-2bit-M-DQ | 2-bit mixed | fail | - | - | hallucinated tool results, fabricated file content, repetition loops | 30min to "complete" Task 1 by inventing AutoSizeStrategy.cs contents matching the prompt's required-fields list. Output was fanfic of the codebase. |
| gemma-4-31B-it-MLX-8bit | 8-bit | - | - | partial | none observed | Task 3 not great - missed analytical depth, but no pathologies. 30B-class ceiling, not a quant issue. |
| (add rows) | | | | | | |

## Operator notes

- Reset between tasks (within one contestant) and between contestants: `git restore .` plus delete any `task*_result.md` files under `llm_bench/`. Confirm clean tree before pasting next prompt.
- Note the contestant's runtime config: model id, quant, temperature, ctx window, oMLX (or other server) version. Stamp in the Notes column.
- If a contestant pollutes its own context with hallucinated content (Task 1 DeepSeek case), kill the session before proceeding to the next task - replaying poisoned context only compounds the failure.
- The Task 3 slog is produced from a baseline binary, not from any contestant's Task 1/Task 2 work. Each task's signal stays clean.
