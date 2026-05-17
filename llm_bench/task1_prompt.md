# Task 1: Settings log at strategy startup

You are working in the AutoSizeStrategy repo. Read AGENTS.md first for project conventions.

## What to do

When the strategy starts (in `OnRun` / equivalent startup path - find it), emit a single log entry that records the active configuration. The log must include every setting that affects sizing or risk decisions.

Find those settings yourself by reading the strategy code. Do not assume any particular list - the set has changed over time and may change again. A faithful answer reflects the codebase as it is now.

The purpose: when reviewing logs later (especially after the user changed settings between runs), this single line should answer "what was the strategy actually configured to do during this run?" without grep-spelunking or guessing.

## Constraints

- Follow AGENTS.md
- Fire exactly once per strategy start, not on every order. Don't log on stop.
- Pick a sensible log level. (Hint: per-modify/cancel operational chatter goes at LogVerbose. Startup config is one-shot reference info - use a level that's visible by default.)
- Do not refactor surrounding code. Don't add a helper class for "future settings."
- No new comments unless the WHY is genuinely non-obvious.
- Verify the build succeeds: `dotnet build AutoSizeStrategy/AutoSizeStrategy.csproj -c Release`

## Deliverable

Write a short summary to `llm_bench/task1_result.md` containing:
1. File(s) and line(s) you changed.
2. The exact log message(s) you emit (so the user can grep for them).
3. Anything you noticed about the existing code that surprised you or that you considered changing but deliberately did not.

Do NOT commit. The operator will review the diff and discard it - this is an evaluation, not real work.
