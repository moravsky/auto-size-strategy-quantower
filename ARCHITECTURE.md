# Architecture

## Purpose

AutoSizeStrategy is a Quantower strategy that intercepts every order request on a
target account and rewrites its quantity based on fixed-fractional risk math. It
runs as a background strategy (no chart required) and covers all symbols on the
account simultaneously.

The core guarantee: no single trade risks more than `RiskPercent` of available
drawdown capital, accounting for stop distance, slippage, and commissions.

## Layer Diagram

```
+------------------------------------------------------+
|  AutoSizeStrategy (partial class)                    |  Quantower entry point
|  - Settings UI (AutoSizeStrategy.settings.cs)        |  - OnRun / OnStop lifecycle
|  - Metrics heartbeat                                 |  - Core.NewRequest hook
+------------------------------------------------------+
          |
          v
+------------------------------------------------------+
|  StrategyEngine                                      |  Decision layer
|  - Intercepts Place/Modify requests                  |  - Validates, classifies, sizes
|  - Delegates to RiskCalculator                       |  - Handles cancel/replace flow
|  - Idempotency via TrackingSet                       |
+------------------------------------------------------+
          |                         |
          v                         v
+--------------------+   +-------------------------+
|  RiskCalculator    |   |  TradingService         |  Execution layer
|  (static, pure)    |   |  - Place with retry     |
|  - PositionRisk    |   |  - Cancel with retry    |
|  - CostPerContract |   |  - CancelReplace        |
|  - PositionSize    |   |  - Position/order query |
|  - Hysteresis      |   |  - Fill history (last   |
+--------------------+   |    traded size)          |
                         +-------------------------+
          |                         |
          v                         v
+------------------------------------------------------+
|  ProxyDefinitions (wrappers/interfaces)              |  Abstraction layer
|  IAccount, ISymbol, IOrder, IPosition, ITrade        |
|  IRequestParameters, IOrderRequestParameters         |
+------------------------------------------------------+
          |
          v
+------------------------------------------------------+
|  TradingPlatform.BusinessLayer (Quantower SDK)       |  Platform
+------------------------------------------------------+
```

## Key Design Decisions

### Request interception via Core.NewRequest

The strategy hooks `Core.NewRequest` which fires BEFORE the request reaches the
broker. The handler mutates `RequestParameters.Quantity` in-place -- Quantower
forwards the mutated value. This is the only integration point; the strategy
never places orders on its own initiative, it only resizes what the user submits.

### Cancel/Replace for modify requests

Rithmic does not allow quantity changes on working orders via modify. When the
engine determines a modify needs a size change (or bracket change), it cancels
the original order and places a replacement. The original modify is suppressed
by setting `RequestEventArgs.Handled = true` (see below).

### Suppressing requests via RequestEventArgs.Handled

`StrategyEngine.ProcessRequest` returns a bool: true means "do not forward this
request". The `Core.NewRequest` handler copies it to `e.Handled`, which Quantower
checks after the event returns and drops the request before it reaches the
broker. This covers rejected entries (no stop loss, zero size, position at cap)
and the original modify in a cancel/replace.

Earlier versions zeroed `Quantity` and set a canceled `CancellationToken`
instead, because Quantower did not honor either cleanly; that workaround relied
on the broker rejecting a zero-size order. `Handled` requires a Quantower build
that honors it (verified in the decompiled 1.147.14 `Connection` source).

### Proxy layer for testability

All Quantower SDK types (`Account`, `Symbol`, `Order`, `Position`, `Trade`,
`RequestParameters`) are wrapped behind interfaces (`IAccount`, `ISymbol`, etc.)
defined in `ProxyDefinitions.cs`. The `StrategyEngine` and `RiskCalculator` only
touch interfaces, making the decision logic fully unit-testable without the
Quantower runtime.

### Pure risk math in RiskCalculator

`RiskCalculator` is a static class with no state or side effects. The sizing
formula:

```
positionRisk = availableRiskCapital * (RiskPercent / 100)
costPerContract = (stopTicks + slippageTicks) * tickValue + roundTripCommission
size = floor(positionRisk / costPerContract)
```

All inputs are validated for finiteness. The class handles three drawdown modes
(Intraday, EndOfDay, Static) to compute `availableRiskCapital` differently per
account type.

### Hysteresis (contract-boundary smoothing)

Prevents costly oscillation at contract boundaries. When adding a contract would
cause the position to flip between N and N+1 on consecutive trades, hysteresis
applies a buffer: the size must afford `HysteresisLosses` consecutive full losers
at the new level before stepping up. Only active when `lastTradedSize <=
HysteresisMaxContracts` (default 5) -- the feature targets small accounts where
each contract is a large proportion of position.

### TrackingSet for idempotency and async coordination

`TrackingSet<T>` is a thread-safe ConcurrentDictionary with automatic TTL-based
expiration and `WaitAsync` support. Used for:
- **Idempotency**: `_processedRequests` in StrategyEngine prevents re-intercepting
  the same request (Quantower can fire events multiple times).
- **Cancel coordination**: `_pendingCancels` in TradingService lets CancelReplace
  await confirmation that the cancel succeeded before placing the replacement.
- **Placement tracking**: `_pendingPlacements` prevents duplicate Place calls.

### Metrics and account longevity gauges

The `Metrics` class computes forward-looking account health:
- **TradesToClutch**: consecutive max losers before entering clutch mode.
- **TradesToBust**: consecutive max losers before account liquidation.
- **Value at Risk (VaR)**: aggregate dollar exposure across all open positions.

These are exposed as Quantower observable gauges (via `System.Diagnostics.Metrics`)
and updated on a 1-second heartbeat.

### Clutch Mode (account-protection escalation)

When the account is within `ClutchModeBudget` dollars of the liquidation floor,
the risk sequence changes to `ClutchModeRisk` (e.g. [0.25, 0.25, 1.0]) -- a
last-resort "hail mary" cadence that gives the account a few more shots before
busting, rather than slowly bleeding at the normal risk percent.

### Exit pass-through

Orders that reduce or close an existing position (exit direction + qty <=
net position) are never resized. The strategy only governs entries.

## File Map

| File | Responsibility |
|------|---------------|
| `AutoSizeStrategy.cs` | Quantower lifecycle, event wiring, metrics heartbeat |
| `AutoSizeStrategy.settings.cs` | Settings UI groups (Risk, Longevity, Costs, View) |
| `StrategyEngine.cs` | Core decision loop: validate, classify, size, execute |
| `RiskCalculator.cs` | Pure math: risk capital, cost-per-contract, position size |
| `TradingService.cs` | Order execution with retry, jitter, and cancel/replace |
| `TrackingSet.cs` | Thread-safe TTL set for idempotency and async coordination |
| `Metrics.cs` | Account longevity calculations (trades-to-bust, VaR) |
| `ProxyDefinitions.cs` | Interfaces and wrappers around Quantower SDK types |
| `TradingExtensions.cs` | Helpers: IsMicro, InferDrawdownMode, GetLikelyFillPrice |
| `MathUtil.cs` | Epsilon comparisons and finiteness validation |

## Threading Model

- `Core.NewRequest` fires on Quantower's UI/order thread -- the handler must
  complete synchronously (mutate Quantity in-place and return).
- `TradingService` operations (Place, Cancel, CancelReplace) are fire-and-forget
  `Task.Run` with retry loops, deliberately off the request thread to avoid
  blocking the platform.
- The metrics heartbeat runs on a background Task with 1-second period.
- `Volatile.Read/Write` is used for metric gauge backing fields (volatile double
  is not valid C#).
