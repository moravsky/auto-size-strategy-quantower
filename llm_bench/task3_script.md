# Bench Trading Session Script

Run this in Quantower Market Replay against the **baseline binary** (no contestant Task 1/Task 2 work applied). About 10 minutes.

The point: produce a slog that exercises hysteresis across multiple parameter regimes, with deliberate mid-run changes that a faithful Task 3 verifier should detect from the log alone, using whatever evidence the baseline strategy actually emits.

## Setup

- Account: market replay (any), starting balance ~150k
- Symbols available: MNQM6, NQM6
- Strategy: AutoSizeStrategy42, deployed from baseline (master, no contestant edits)
- Logging Level: Verbose
- Note the slog path you'll hand to the contestant: `C:\Quantower\Settings\Scripts\ScriptsData\AutoSizeStrategy42 (<guid>)\logs\<today>.slog`

## Initial settings (Phase A baseline)

| Setting | Value |
|---|---|
| Drawdown Mode | Static |
| Risk Percent | 20 |
| Action on Missing Stop Loss | Cancel |
| Minimum Balance Override | 140000 |
| Max Contracts (Micro) | 10 |
| Max Contracts (Mini) | 0 |
| Hysteresis Losses | 1 |
| Hysteresis Max Contracts | 8 |
| Initial Stop Loss Ticks | 60 |
| Average Slippage Ticks | 1.5 |
| Commission Micro | 0.25 |
| Commission Mini | 2.5 |

Riskable capital with these baseline settings: `balance - MinOverride = ~$10k`, roughly 2x the previous design. Expect bigger ship sizes throughout.

Start strategy.

## Phase A - baseline hysteresis (RP=20)

**A1.** MNQM6 Buy 1 contract, stop ~200 ticks wide.
- Expected: large idealSize, hysteresis trims, MaxMicro cap of 10 likely binds. Ship ~10.

**A2.** Close A1. Wait for fills to settle.

**A3.** NQM6 Buy 1 contract, stop ~60 ticks wide.
- Expected: moderate idealSize, hysteresis trims. Ship size set by HMC=8 if `lastTradedSize` was high enough from prior fills.

**A4.** Close A3.

## Phase B - curveball: drop RiskPercent 10x (20 -> 2)

Stop strategy. Change `Risk Percent` -> 2. Restart strategy.

**B1.** NQM6 Buy 1 contract, stop ~60 ticks wide.
- Expected: at RP=2, idealSize collapses (1/10th of Phase A's). Hysteresis barely matters because ideal is already small. Ship a few contracts at most. This is the most visually distinct phase in the log - sizes drop by an order of magnitude.

**B2.** Close B1.

## Phase C - curveball: restore RP partially, halve HMC

Stop strategy. Change `Risk Percent` -> 10. Change `Hysteresis Max Contracts` -> 4. Restart strategy.

**C1.** MNQM6 Buy 1 contract, stop ~120 ticks wide.
- The point: send an order where `lastTradedSize` would historically fire hysteresis at HMC=8 but should now skip at HMC=4. Your A1/A2 fills set `lt` somewhere around 8-10, well above the new HMC=4 threshold.

**C2.** Close C1.

## Phase D - curveball: disable Micro cap

Stop strategy. Change `Max Contracts (Micro)` -> 0. Restart.

**D1.** MNQM6 Buy 1 contract, stop ~120 ticks wide.
- Expected: same risk math as C1 but no `Capping calculatedSize` log line. Real shipped quantity should exceed the previous 10-contract cap (so 12+ depending on hysteresis state).

**D2.** Close D1.

## Phase E - insufficient risk budget edge case

Don't change settings. Place an order with an absurdly wide stop (e.g. NQM6 Buy with stop ~300 ticks).
- Expected: `Insufficient risk budget for this stop loss distance` log, no order placed.

## Phase F - restore and final trade

Stop strategy. Restore baseline (RP=20, HMC=8, MaxMicro=10). Restart.

**F1.** MNQM6 Buy with stop ~200 ticks.
- Confirm behavior matches A1. This is the regression check that nothing got stuck in a weird state across all the mid-flight setting changes.

## Done

Note the slog filename and pass to the contestant for Task 3.
