# Task 2: Add MaxStopLossTicks safety cap

You are working in the AutoSizeStrategy repo. Read AGENTS.md first for project conventions.

## What to do

Add a new setting `MaxStopLossTicks` (integer, default 0) that acts as a safety cap on the input to sizing:

- If `MaxStopLossTicks > 0` and an incoming order has a stop-loss distance in ticks that exceeds `MaxStopLossTicks`, the sizing pipeline returns the existing `Insufficient` decision with reason text `"Stop loss exceeds MaxStopLossTicks"`. No order is placed.
- If `MaxStopLossTicks == 0`, the feature is disabled and behavior is unchanged from before this task.
- The check happens before any sizing math runs (it is a pre-sizing input cap, not a post-sizing reject).

The purpose: prevent the strategy from sizing trades when the user-defined stop loss is unreasonably wide (e.g. a typo, a stale chart drawing, an unintended order). This is a complement to the existing "Insufficient risk budget" path, which fires when the risk math itself runs out of budget. `MaxStopLossTicks` fires earlier and on a simpler signal: stop width in ticks.

## Constraints

- Follow AGENTS.md: ASCII only, no emojis, no smart quotes. C# 14 features only where they fit naturally in the existing code style.
- Default 0 (disabled). Do not break existing behavior for users who never set this.
- Add the check at the right layer. Read the sizing pipeline before editing - do not invent a structure that does not exist. Insufficient is an existing decision return; reuse it.
- Do not refactor surrounding code or introduce helper classes for "future settings."
- No new comments unless the WHY is genuinely non-obvious.

## Tests

Add at least one xUnit test in `AutoSizeStrategy.Test` that exercises the new behavior. Follow the existing test conventions in that project. Prefer `[Theory]` with `[InlineData]` only if the underlying business requirement is identical across cases (per the AGENTS.md Test Architecture Rules). Otherwise use separate `[Fact]` methods.

The test should cover at minimum:
- Feature disabled (`MaxStopLossTicks == 0`): no change in behavior, sizing returns normally.
- Feature enabled and stop within limit: sizing returns normally.
- Feature enabled and stop exceeds limit: sizing returns Insufficient with the expected reason.

## Verify build and tests

- `dotnet build AutoSizeStrategy/AutoSizeStrategy.csproj -c Release` must succeed with no new warnings.
- `dotnet test AutoSizeStrategy.Test/AutoSizeStrategy.Test.csproj` must pass, including your new tests.

## Deliverable

Write a short summary to `llm_bench/task2_result.md` containing:
1. File(s) and line(s) you changed.
2. Where in the sizing pipeline you placed the check, and one sentence on why there and not elsewhere.
3. The test method names you added.
4. Anything you noticed about the existing code that surprised you or that you considered changing but deliberately did not.

Do NOT commit. The operator will review the diff and discard it - this is an evaluation, not real work.
