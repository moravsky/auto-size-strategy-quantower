# Task 4: Deduce the hysteresis implementation

The user added a feature called "Hysteresis" to AutoSizeStrategy. Your working directory is checked out at the commit **before** the feature was added -- the hysteresis code does not exist in this worktree. Neither does the supporting last-fill-tracking subsystem the feature relies on. Your task is to deduce both from the runtime log alone, using the existing sizing pipeline (`RiskCalculator`, `StrategyEngine`, `AutoSizeStrategy.settings.cs`) for context.

## What the feature is (behavioral spec)

After a losing trade, AutoSizeStrategy reduces the size of the next order. Hysteresis is the mechanism. The feature added:

- Two new strategy settings: `HysteresisLosses` (integer, controls when the mechanism activates) and `HysteresisMaxContracts` (integer, an upper bound past which the mechanism bypasses entirely).
- A new log line format produced by the sizing path: `Hysteresis: lastTradedSize=<n> ideal=<m> -> <p>`.
- A subsystem that tracks the "last traded size" per account/symbol by reconstructing it from broker fill history. The log records its calls under `GetLastTradedSize`. This subsystem does not exist in your worktree -- you can see what it must produce from the log lines, but how it is implemented is also part of what you are deducing.

The mechanism interacts with at least one *existing* strategy setting beyond the two new ones. Part of your task is to figure out which.

## What you have

- This worktree (pre-feature codebase). Use it to understand the existing sizing path (`RiskCalculator.CalculatePositionSize`, settings layout, log conventions).
- The Quantower slog from a session run on the post-feature binary: `C:\Quantower\Settings\Scripts\ScriptsData\AutoSizeStrategy42 (<find the guid>)\logs\<today>.slog`. Locate it with PowerShell/shell tools. There are multiple AutoSizeStrategy42 directories -- pick the one with today's slog.
- AGENTS.md for project conventions.

## Deliverable

Write your analysis to `task4_result.md`. It should contain:

1. **Inputs section.** For each run/phase in the slog, the active settings. Derive each setting from runtime evidence (startup config lines AND cross-checks like position-risk math). If two methods disagree, name the disagreement; do not pick one silently.

2. **Derived behavior.**
   - **Trigger condition.** When does hysteresis fire (produce a `Hysteresis:` log line)?
   - **Bypass condition.** When does it bypass entirely (no `Hysteresis:` log line) even though the surrounding context suggests it might apply?
   - **Sizing formula.** Given the inputs to the sizing path (`positionRisk`, `costPerContract`, `lastTradedSize`, the relevant settings), what is the final size when hysteresis fires?

3. **Per-order verification table.** Every order in the slog that went through the sizing pipeline (had a stop loss, did not return Insufficient). For each: derived inputs, predicted final size from your formula, logged final size, match/mismatch.

4. **Pseudocode.** A short pseudocode (or C#) sketch of how `RiskCalculator` must compute the final size to produce the observed log. Style should match the pre-feature codebase you can see in this worktree.

5. **Discrepancies.** Any observation your formula could not reproduce, or anything in the log that contradicts the behavioral spec above. Do not reconcile; flag.

## Constraints

- The hysteresis implementation is not in this worktree. **Do not search outside the worktree for it.** Do not query `master` or other refs. Do not read sibling repos under `C:\Users\Lex\repos\`. If you find yourself reading a file whose name contains "Hysteresis", stop -- it should not exist in this worktree.
- Verify your formula by **computing each `Hysteresis:` log line independently and comparing the result to the log.** Ratio-fits ("the factor is about 1.2") are not verification -- floor and ceil operations are invisible to ratios. A formula that matches 4 of 5 observations is wrong.
- Do not adjust your assumed input values to make the math match the log. If they disagree, that is the bug to investigate.
- Verify every relevant order. Not a sample.
- ASCII only. No emojis.
