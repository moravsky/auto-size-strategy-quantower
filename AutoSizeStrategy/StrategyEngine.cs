using System;
using System.Collections.Generic;
using System.Threading;
using TradingPlatform.BusinessLayer;

namespace AutoSizeStrategy
{
    public class StrategyEngine(IStrategyContext context) : IDisposable
    {
        private readonly TrackingSet<long> _processedRequests = new();

        public void ProcessRequest(RequestParameters requestParameters)
        {
            var wrapper = RequestParametersWrapper.Create(requestParameters);
            ProcessRequest(wrapper);
        }

        public virtual void ProcessRequest(IRequestParameters requestParameters)
        {
            if (requestParameters is not IOrderRequestParameters orderRequestParameters)
                return;

            context.Logger.LogVerbose(
                $"ProcessRequest entry: type={requestParameters.GetType().Name} reqId={orderRequestParameters.RequestId} " +
                $"symbol={orderRequestParameters.Symbol.Name} side={orderRequestParameters.Side}"
            );

            if (!PerformInitialValidations(orderRequestParameters))
                return;

            double netPosition = context.TradingService.GetNetPositionQuantity(
                orderRequestParameters.Account,
                orderRequestParameters.Symbol
            );

            if (orderRequestParameters.IsExitForPosition(netPosition))
            {
                context.Logger.LogVerbose(
                    $"Passing through opposite side request {orderRequestParameters.RequestId}. NetPos: {netPosition}"
                );
                return;
            }

            bool hasStopLoss = orderRequestParameters.StopLossItems?.Count > 0;
            if (!hasStopLoss && context.Settings.MissingStopLossAction == MissingStopLossAction.Reject)
            {
                context.Logger.LogInfo($"Order request {orderRequestParameters.RequestId} cancelled: stop loss required");
                orderRequestParameters.Quantity = 0;
                return;
            }

            int targetQuantity = DetermineTargetQuantity(orderRequestParameters, netPosition);

            if (targetQuantity <= 0)
            {
                HandleZeroQuantity(requestParameters, orderRequestParameters);
                return;
            }

            ExecuteOrderUpdate(requestParameters, orderRequestParameters, targetQuantity);
        }

        private bool PerformInitialValidations(IOrderRequestParameters orderRequestParameters)
        {
            if (context.Settings.CurrentAccount == null)
            {
                context.Logger.LogError("Target account not set, cannot continue");
                return false;
            }

            if (
                context.Settings.DrawdownMode == DrawdownMode.EndOfDay
                && context.Settings.MinAccountBalanceOverride == 0
            )
            {
                context.Logger.LogError(
                    "End of day drawdown accounts require Minimum Balance Override"
                );
                return false;
            }

            if (context.Settings.CurrentAccount.Id != orderRequestParameters.Account.Id)
                return false;

            // Idempotency check
            if (!_processedRequests.TryTrack(orderRequestParameters.RequestId))
            {
                context.Logger.LogVerbose(
                    $"Order request {orderRequestParameters.RequestId} has already been processed - passing through unchanged"
                );
                return false;
            }

            return true;
        }

        private int DetermineTargetQuantity(IOrderRequestParameters orderRequestParameters, double netPosition)
        {
            int calculatedSize;
            bool hasStopLoss = orderRequestParameters.StopLossItems != null && orderRequestParameters.StopLossItems.Count > 0;

            if (!hasStopLoss && context.Settings.MissingStopLossAction == MissingStopLossAction.Ignore)
            {
                // Bypass just the risk math, but still subject this to Caps and Position limits!
                context.Logger.LogInfo($"Order request {orderRequestParameters.RequestId} has no stop loss - bypassing risk math");
                calculatedSize = (int)orderRequestParameters.Quantity;
            }
            else if (hasStopLoss)
            {
                calculatedSize = CalculateRiskBasedSize(orderRequestParameters);
                if (calculatedSize == 0)
                    return 0;
            }
            else
            {
                return 0;
            }

            calculatedSize = ApplyMaxContractsCap(calculatedSize, orderRequestParameters.Symbol);

            // Adjust for current net position
            bool isReversal = orderRequestParameters.Side.IsExitDirection(netPosition);
            int remainingCapacity = isReversal
                ? (int)Math.Abs(netPosition) + calculatedSize
                : calculatedSize - (int)Math.Abs(netPosition);

            context.Logger.LogVerbose(
                $"Position adjustment: netPos={netPosition} calculatedSize={calculatedSize} " +
                $"isReversal={isReversal} remainingCapacity={remainingCapacity}"
            );

            if (remainingCapacity <= 0)
            {
                context.Logger.LogInfo($"Request {orderRequestParameters.RequestId} cancelled: position already at or above target size ({calculatedSize})");
                return 0;
            }

            return remainingCapacity;
        }

        private int CalculateRiskBasedSize(IOrderRequestParameters orderRequestParameters)
        {
            DrawdownMode drawdownMode = context.Settings.DrawdownMode;
            var account = orderRequestParameters.Account;

            double positionRisk = RiskCalculator.CalculatePositionRisk(
                account,
                context.Settings.RiskPercent,
                drawdownMode,
                out var calculationReason,
                minAccountBalanceOverride: context.Settings.MinAccountBalanceOverride
            );

            if (positionRisk <= 0)
            {
                context.Logger.LogInfo($"Risk=0 for {account.Id}. Reason: {calculationReason}");
                return 0;
            }

            var riskCapital = RiskCalculator.GetAvailableRiskCapital(
                account,
                context.Settings.DrawdownMode,
                out _,
                context.Settings.MinAccountBalanceOverride
            );

            context.Logger.LogInfo(
                $"Account balance:{account.Balance} risk capital: {riskCapital} position risk:{positionRisk}"
            );

            var symbol = orderRequestParameters.Symbol;
            double entryPrice = orderRequestParameters.GetLikelyFillPrice();
            double tickSize = symbol.TickSize;
            double tickValue = symbol.GetTickCost(entryPrice);

            if (!double.IsFinite(tickValue) || tickValue <= 0)
            {
                context.Logger.LogError(
                    $"Symbol {symbol.Name} tick value unavailable ({tickValue}), cancelling request {orderRequestParameters.RequestId}"
                );
                return 0;
            }

            var slTpHolder = orderRequestParameters.StopLossItems[0];
            double stopDistanceTicks = RiskCalculator.GetStopDistanceTicks(
                slTpHolder,
                tickSize,
                entryPrice
            );

            context.Metrics.LastSymbol = symbol;
            context.Metrics.LastStopDistanceTicks = stopDistanceTicks;

            double roundTripCommission = context.Settings.GetCommission(symbol) * 2;
            double slippageTicks = context.Settings.AverageSlippageTicks;

            double costPerContract = RiskCalculator.CalculateCostPerContract(
                stopDistanceTicks,
                tickValue,
                slippageTicks,
                roundTripCommission
            );

            context.Logger.LogInfo(
                $"[{symbol.Name}] cost per contract: {costPerContract:F2}, ({stopDistanceTicks}T stop + {slippageTicks}T slip) * {tickValue} tickValue + ${roundTripCommission:F2} comm"
            );

            int lastTradedSize = context.TradingService.GetLastTradedSize(
                orderRequestParameters.Account,
                orderRequestParameters.Symbol
            );

            double effectiveHysteresis = context.Settings.HysteresisLosses
                * context.Settings.RiskPercent / 100.0;

            var sizing = RiskCalculator.CalculatePositionSize(
                positionRisk,
                costPerContract,
                effectiveHysteresis,
                context.Settings.HysteresisMaxContracts,
                lastTradedSize
            );

            if (sizing.Size != sizing.IdealSize)
            {
                context.Logger.LogInfo(
                    $"Hysteresis: lastTradedSize={lastTradedSize} ideal={sizing.IdealSize} -> {sizing.Size}"
                );
            }

            return sizing.Size;
        }

        private void HandleZeroQuantity(IRequestParameters requestParameters, IOrderRequestParameters orderRequestParameters)
        {
            string logMessage = "Insufficient risk budget for this stop loss distance";

            // If this happened because they modified an existing order's SL to be too wide,
            // we must aggressively cancel the working order to protect them.
            if (requestParameters is IModifyOrderRequestParameters modifyZero)
            {
                logMessage +=
                    $". Request {modifyZero.RequestId}: SL too wide, cancelling order {modifyZero.OrderId}";
                context.TradingService.Cancel(modifyZero.OrderId);
            }

            context.Logger.LogInfo(logMessage);

            orderRequestParameters.Quantity = 0;
        }

        private int ApplyMaxContractsCap(int calculatedSize, ISymbol symbol)
        {
            int sizeCap = symbol.IsMicro()
                ? context.Settings.MaxContractsMicro
                : context.Settings.MaxContractsMini;

            if (sizeCap > 0 && calculatedSize > sizeCap)
            {
                context.Logger.LogInfo($"Capping calculatedSize from {calculatedSize} to {sizeCap} (Max Contracts limit)");
                return sizeCap;
            }

            return calculatedSize;
        }

        private void ExecuteOrderUpdate(IRequestParameters requestParameters, IOrderRequestParameters orderRequestParameters, int finalQuantity)
        {
            if (requestParameters is IModifyOrderRequestParameters modifyOrderRequestParameters)
            {
                if (RequiresCancelReplace(modifyOrderRequestParameters, finalQuantity))
                {
                    var replacementParams = IPlaceOrderRequestParameters.FromModify(modifyOrderRequestParameters, finalQuantity);
                    // Mark as processed so ProcessRequest doesn't re-intercept
                    _processedRequests.TryTrack(replacementParams.RequestId);
                    context.TradingService.CancelReplace(
                        modifyOrderRequestParameters.OrderId,
                        replacementParams
                    );
                    // Quantower does not reliably respect CancellationToken -- also zero out
                    // Quantity so the original Modify becomes a no-op if it reaches the exchange.
                    orderRequestParameters.CancellationToken = new CancellationToken(canceled: true);
                    orderRequestParameters.Quantity = 0;
                }
                else
                {
                    // Price-only or no-op modify: Rithmic does in-place modify, no margin race to dodge.
                    context.Logger.LogVerbose(
                        $"Pass-through modify order {modifyOrderRequestParameters.OrderId} " +
                        $"reqId={modifyOrderRequestParameters.RequestId}"
                    );
                }
            }
            else if (!MathUtil.Equals(orderRequestParameters.Quantity, finalQuantity))
            {
                context.Logger.LogInfo(
                    $"Changed request {orderRequestParameters.RequestId} quantity from {orderRequestParameters.Quantity} to {finalQuantity}."
                );
                orderRequestParameters.Quantity = finalQuantity;
            }
        }

        private bool RequiresCancelReplace(IModifyOrderRequestParameters modify, int finalQuantity)
        {
            var existing = context.TradingService.FindOrder(modify.OrderId);
            if (existing == null)
                return true; // unknown state -- play safe and force cancel/replace

            if (!MathUtil.Equals(existing.TotalQuantity, finalQuantity))
                return true;

            return !BracketListsEqual(existing.StopLossItems, modify.StopLossItems)
                || !BracketListsEqual(existing.TakeProfitItems, modify.TakeProfitItems);
        }

        private static bool BracketListsEqual(IReadOnlyList<SlTpHolder> a, IReadOnlyList<SlTpHolder> b)
        {
            int aCount = a?.Count ?? 0;
            int bCount = b?.Count ?? 0;
            if (aCount != bCount)
                return false;
            for (int i = 0; i < aCount; i++)
            {
                if (!BracketEquals(a[i], b[i]))
                    return false;
            }
            return true;
        }

        private static bool BracketEquals(SlTpHolder a, SlTpHolder b)
        {
            if (a == null && b == null) return true;
            if (a == null || b == null) return false;
            // Quantower NaNs the bracket qty when its offset changes; that's signaling for
            // "track parent fill", not a real diff. Compare only the offset/price + measurement.
            return a.PriceMeasurement == b.PriceMeasurement
                && MathUtil.Equals(a.Price, b.Price);
        }
        public void ReportCompletedRequest(RequestParameters requestParameters, object requestResult)
        {
            if (requestParameters is PlaceOrderRequestParameters placeOrderRequestParameters
                && requestResult is TradingOperationResult { Status: TradingOperationResultStatus.Success })
            {
                context.TradingService.ReportPlacedOrder(placeOrderRequestParameters.RequestId);
            }
        }

        public void ReportCancelledOrder(string orderId)
        {
            context.TradingService.ReportCancelledOrder(orderId);
        }

        public void Dispose()
        {
            context.Dispose();
            _processedRequests.Dispose();
            GC.SuppressFinalize(this);
        }
    }
}
