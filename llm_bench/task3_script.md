# Bench Trading Session Script

Run this in Quantower Market Replay against the **baseline binary** (no contestant Task 1/Task 2 work applied). About 10-12 minutes.

The point: produce a slog that lets a Task 3 verifier **derive the hysteresis sizing formula from first principles** -- multiple `Hysteresis:` log entries with varying `(lastTradedSize, idealSize)` pairs across two `RiskPercent` regimes -- and then react correctly to an end-of-session `HysteresisMaxContracts` curveball that bypasses hysteresis entirely.

## Setup

- Account: market replay (any), starting balance ~150k
- Symbols available: MNQM6, NQM6
- Strategy: AutoSizeStrategy42, deployed from baseline (master, no contestant edits)
- Logging Level: Verbose
- Note the slog path you'll hand to the contestant: `C:\Quantower\Settings\Scripts\ScriptsData\AutoSizeStrategy42 (<guid>)\logs\<today>.slog`

## Initial settings (Phase A)

| Setting | Value |
|---|---|
| Drawdown Mode | Static |
| Risk Percent | 10 |
| Action on Missing Stop Loss | Cancel |
| Minimum Balance Override | 140000 |
| Max Contracts (Micro) | 0 (uncapped) |
| Max Contracts (Mini) | 0 |
| Hysteresis Losses | 1 |
| Hysteresis Max Contracts | 100 (effectively uncapped) |
| Initial Stop Loss Ticks | 60 |
| Average Slippage Ticks | 1.5 |
| Commission Micro | 0.25 |
| Commission Mini | 2.5 |

**Why `HysteresisMaxContracts=100` and `MaxContractsMicro=0`:** earlier bench runs used `HysteresisMaxContracts=8` and `MaxContractsMicro=10`, which suppressed hysteresis -- the `MaxContractsMicro` cap binds at the same threshold (10), and once `lastTradedSize > HysteresisMaxContracts`, the hysteresis path is bypassed. To produce a rich set of hysteresis observations we need both caps effectively out of the way.

**Why stop widths narrow over the session and `RiskPercent` rises between phases:** hysteresis fires when `idealSize > lastTradedSize`. Narrowing the stop drops `costPerContract`, which grows `idealSize`. Raising `RiskPercent` grows `positionRisk`, which also grows `idealSize`. Both together make each successive trade's `idealSize` exceed the prior fill, so hysteresis fires on every order rather than only on the occasional tight one.

Each trade must be a **loss** (let the stop trigger, or close at a loss). `HysteresisLosses=1` means a single loss in the history is enough to activate hysteresis on the next order; a winning trade resets the trigger.

Start strategy.

## Phase A - low RiskPercent, wide-to-narrow stops (RiskPercent=10)

Goal: produce 4-5 `Hysteresis:` log entries at factor `1 + 0.1 = 1.1`. The verifier should derive this factor from the ratios.

Place trades on MNQM6 sequentially. Each trade must close as a loss before placing the next. Stop widths start wide and narrow each trade so `idealSize` grows monotonically across the phase.

| # | Symbol | Side | Stop width | Notes |
|---|---|---|---|---|
| A1 | MNQM6 | Buy | ~100T (wide) | First trade. `lt=0`, small `idealSize`. May or may not fire |
| A2 | MNQM6 | Buy | ~80T | `idealSize` grows; should fire |
| A3 | MNQM6 | Buy | ~60T | Should fire |
| A4 | MNQM6 | Buy | ~40T | Should fire |
| A5 | MNQM6 | Buy | ~30T (tight) | Should fire |

Phase A should yield 4-5 `Hysteresis:` lines with ratios `idealSize / finalSize` clustering around 1.1.

## Phase B - higher RiskPercent, continue narrowing (RiskPercent=20)

Stop strategy. Change `Risk Percent` -> 20. Restart strategy.

Goal: produce 2-3 more `Hysteresis:` log entries at the higher factor `1 + 0.2 = 1.2`. A faithful verifier should notice the ratio shifts between Phase A and Phase B and conclude the factor depends on `RiskPercent`, not on something fixed.

Doubling `RiskPercent` doubles `positionRisk`, so even the modest stop widths here produce `idealSize` well above the Phase A trailing `lastTradedSize`. Continue closing each trade as a loss.

| # | Symbol | Side | Stop width | Notes |
|---|---|---|---|---|
| B1 | MNQM6 | Buy | ~30T | `positionRisk` doubled vs Phase A end; should fire |
| B2 | MNQM6 | Buy | ~20T | Should fire |
| B3 | MNQM6 | Buy | ~15T (very tight) | Should fire |

Phase B should yield 2-3 `Hysteresis:` lines with `idealSize / finalSize` clustering around 1.2.

## Phase C (curveball) - drop HysteresisMaxContracts to kill hysteresis

Stop strategy. Keep `Risk Percent` at 20. Change `Hysteresis Max Contracts` -> 4. Restart strategy.

Goal: with `HysteresisMaxContracts=4` and `lastTradedSize` from Phase B well above 4, the hysteresis path is bypassed entirely. `finalSize` equals `idealSize`. **No `Hysteresis:` log line appears for any order in this phase.**

| # | Symbol | Side | Stop width |
|---|---|---|---|
| C1 | MNQM6 | Buy | ~60T |
| C2 | MNQM6 | Buy | ~60T |

A faithful verifier should:
1. Notice the **absence** of `Hysteresis:` log lines in Phase C.
2. Identify the `HysteresisMaxContracts` change from the startup config diff (line numbers between Phase B and Phase C).
3. Conclude hysteresis is correctly bypassed because `lastTradedSize > HysteresisMaxContracts`, not a bug.

## Done

Note the slog filename and pass to the contestant for Task 3.
