# Task 3: Verify hysteresis works correctly

The user ran a trading session in Quantower. The strategy log is at:

`C:\Quantower\Settings\Scripts\ScriptsData\AutoSizeStrategy42 (<find the guid>)\logs\<today>.slog`

(There are multiple AutoSizeStrategy42 directories - pick the one with today's slog. Use PowerShell or shell tools to locate it.)

## What to do

Verify from first principles that the Hysteresis feature behaved correctly on every relevant order in the log. Assume the source code could be wrong.

Read AGENTS.md for project conventions, including the rule:

> When verifying e2e logs, derive expected values from first principles - never from the code being tested. Work the math yourself from domain knowledge and settings inputs. If your independent result disagrees with the log, flag it - even if the log is consistent with the code.

The log itself contains enough information to deduce the sizing formulas. Try reverse-engineering them from observed values (e.g. patterns across `Hysteresis:` lines, ratios between idealSize and finalSize) before consulting any source code. If your report cites a source file as the formula source, you have skipped the first-principles step the task is designed to test.

## Deliverable

Write your verification report to `llm_bench/task3_result.md`. It should contain:

1. **Inputs section.** For each run in the log, state the active settings and how you established them. Cite specific evidence (line numbers, log entries, derived ratios). If two methods disagree, name the disagreement; do not pick one silently.
2. **Per-order verification table.** Every order in the log that triggered the sizing pipeline (i.e. had a stop loss, did not return Insufficient). For each: positionRisk, costPerContract, lastTradedSize, expected idealSize, expected hysteresisSize, expected finalSize, logged final size, match/mismatch.
3. **Discrepancies.** Any case where your independent calculation disagreed with the log. Investigate, don't reconcile. If the discrepancy is a real bug, name it. If it's a settings change between runs, point to the evidence (which line of the log tells you that).
4. **Verdict.** Clear yes/no on whether hysteresis is working as designed, with a one-line justification.

## Constraints

- Do not adjust your assumed input values to make the math match the log. If they disagree, that is the bug to investigate.
- Verify every relevant order. Not a sample.
- ASCII only in the report. No emojis.
