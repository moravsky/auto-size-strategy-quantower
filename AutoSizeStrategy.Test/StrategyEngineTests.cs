using Moq;
using TradingPlatform.BusinessLayer;
using static AutoSizeStrategy.Test.SdkTestHelpers;

namespace AutoSizeStrategy.Test
{
    public class StrategyEngineTests
    {
        private readonly Mock<IStrategyLogger> _loggerMock;
        private readonly Mock<IStrategyContext> _contextMock;
        private readonly Mock<IStrategySettings> _settingsMock;
        private readonly Mock<ITradingService> _serviceMock;
        private readonly Mock<IAccount> _accountMock;
        private readonly Mock<ISymbol> _symbolMock;
        private readonly StrategyEngine _engine;

        public StrategyEngineTests()
        {
            _loggerMock = new Mock<IStrategyLogger>();
            _contextMock = new Mock<IStrategyContext>();
            _settingsMock = new Mock<IStrategySettings>();
            _serviceMock = new Mock<ITradingService>();
            _accountMock = new Mock<IAccount>();
            _symbolMock = new Mock<ISymbol>();

            _contextMock.SetupGet(c => c.Logger).Returns(_loggerMock.Object);
            _contextMock.SetupGet(c => c.Settings).Returns(_settingsMock.Object);
            _contextMock.SetupGet(c => c.TradingService).Returns(_serviceMock.Object);
            _serviceMock
                .Setup(c => c.GetNetPositionQuantity(It.IsAny<IAccount>(), It.IsAny<ISymbol>()))
                .Returns(0);

            _settingsMock.SetupGet(s => s.CurrentAccount).Returns(_accountMock.Object);
            _settingsMock.SetupGet(s => s.RiskPercent).Returns(10.0);
            _settingsMock
                .SetupGet(s => s.MissingStopLossAction)
                .Returns(MissingStopLossAction.Reject);
            _settingsMock.SetupGet(s => s.MinAccountBalanceOverride).Returns(0.0);
            _settingsMock.SetupGet(s => s.MaxContractsMicro).Returns(0);
            _settingsMock.SetupGet(s => s.MaxContractsMini).Returns(0);
            _settingsMock.SetupGet(s => s.DrawdownMode).Returns(DrawdownMode.Static);
            _settingsMock.SetupGet(s => s.LoggingLevel).Returns(LoggingLevel.Verbose);
            _settingsMock.SetupGet(s => s.CommissionMicro).Returns(0.25);
            _settingsMock.SetupGet(s => s.CommissionMini).Returns(2.50);
            _settingsMock.SetupGet(s => s.AverageSlippageTicks).Returns(1.0);

            var metrics = new Metrics(_settingsMock.Object);
            _contextMock.SetupGet(c => c.Metrics).Returns(metrics);

            // Default Account (Sim)
            _accountMock.SetupGet(a => a.Id).Returns("SimDefault");
            _accountMock.SetupGet(a => a.Balance).Returns(150_000.0);

            // Default Symbol (MES-like)
            _symbolMock.SetupGet(s => s.Id).Returns("MES@CME");
            _symbolMock.SetupGet(s => s.Name).Returns("MES");
            _symbolMock.SetupGet(s => s.TickSize).Returns(0.25);
            _symbolMock.SetupGet(s => s.Last).Returns(5000.0);
            _symbolMock.Setup(s => s.GetTickCost(It.IsAny<double>())).Returns(5); // $5/tick

            _engine = new StrategyEngine(_contextMock.Object);
        }

        private ModifyOrderRequestParametersWrapper CreateModifyWrapper(
            string accountId,
            double balance,
            string orderId,
            double quantity,
            List<SlTpHolder>? stopLossItems = null,
            List<SlTpHolder>? takeProfitItems = null
        )
        {
            // Match the settings mock's account ID so the engine's validation passes
            _accountMock.SetupGet(a => a.Id).Returns(accountId);

            var sdkModify = new ModifyOrderRequestParameters
            {
                Account = CreateFakeAccount(accountId, balance),
                Symbol = CreateFakeSymbol("MES@CME", "MES", tickSize: 0.25, tickCost: 5.0, last: 5000.0),
                Side = Side.Buy,
                Price = 5000.0,
                OrderTypeId = OrderType.Limit,
                OrderId = orderId,
                Quantity = quantity,
            };

            if (stopLossItems != null)
                sdkModify.StopLossItems.AddRange(stopLossItems);
            if (takeProfitItems != null)
                sdkModify.TakeProfitItems.AddRange(takeProfitItems);

            return new ModifyOrderRequestParametersWrapper(sdkModify);
        }

        #region Drawdown Logic Tests (Intraday vs EOD vs Static)

        public static TheoryData<
            string,
            double,
            Dictionary<string, string>,
            double
        > DrawdownScenarios
        {
            get
            {
                var data = new TheoryData<string, double, Dictionary<string, string>, double>
                {
                    // INTRADAY SCENARIO (TPPRO)
                    // Uses 'AutoLiquidateThresholdCurrentValue' to calculate risk.
                    {
                        "TPPRO123456", 150_000, new Dictionary<string, string>
                        {
                            // The trailing drawdown level (High Water Mark - Drawdown Limit)
                            { "AutoLiquidateThresholdCurrentValue", "145500" },
                        },
                        4
                    },
                    // STATIC SCENARIO (Personal/Sim)
                    // No Thresholds provided. Uses raw Balance.
                    { "SimPersonal", 150_000, new Dictionary<string, string>(), 142 },
                };

                return data;
            }
        }

        [Theory]
        [MemberData(nameof(DrawdownScenarios))]
        public void ProcessRequest_InfersMode_AndCalculatesCorrectly(
            string accountId,
            double balance,
            Dictionary<string, string> additionalInfo,
            double expectedQty
        )
        {
            _accountMock.SetupGet(a => a.Id).Returns(accountId);
            _accountMock.SetupGet(a => a.Balance).Returns(balance);
            _accountMock.SetupGet(a => a.AdditionalInfo).Returns(additionalInfo);

            // Infer the mode from account ID to match what the settings UI would default to
            var tempAccount = _accountMock.Object;
            _settingsMock.SetupGet(s => s.DrawdownMode).Returns(tempAccount.InferDrawdownMode());

            // Stop: 5 pts = 20 ticks. Value: 20 ticks * $5 = $100 risk per contract.
            var request = CreateValidRequest(quantity: 1000, stopDistanceTicks: 20);

            bool handled = _engine.ProcessRequest(request);

            Assert.False(handled);
            Assert.Equal(expectedQty, request.Quantity);
        }

        [Fact]
        public void ProcessRequest_InfersMode_TightTrailingStop_Cancels()
        {
            // EDGE CASE: TIGHT TRAILING STOP
            // Trailing stop very close to balance leaves no risk budget.
            _accountMock.SetupGet(a => a.Id).Returns("TPPRO149900");
            _accountMock.SetupGet(a => a.Balance).Returns(150_000.0);
            _accountMock.SetupGet(a => a.AdditionalInfo).Returns(new Dictionary<string, string>
            {
                { "AutoLiquidateThresholdCurrentValue", "149900" },
            });
            _settingsMock.SetupGet(s => s.DrawdownMode).Returns(_accountMock.Object.InferDrawdownMode());

            var request = CreateValidRequest(quantity: 1000, stopDistanceTicks: 20);

            bool handled = _engine.ProcessRequest(request);

            Assert.True(handled);
        }

        [Fact]
        public void ProcessRequest_EOD_UsesOverride_WhenSet()
        {
            _settingsMock.SetupGet(s => s.MinAccountBalanceOverride).Returns(147_966.0);
            _settingsMock.SetupGet(s => s.DrawdownMode).Returns(DrawdownMode.EndOfDay);
            _accountMock.SetupGet(a => a.Id).Returns("TPT123456");
            _accountMock.SetupGet(a => a.Balance).Returns(151_438.25);
            _accountMock.SetupGet(a => a.AdditionalInfo).Returns(new Dictionary<string, string>());

            // Available = 151438.25 - 147966 = 3472.25
            // Risk 10% = 347.225
            // Stop 20 ticks * $5 = $100/contract
            // Size = 347.225 / 100 = 3.47 -> 3
            var request = CreateValidRequest(quantity: 1000, stopDistanceTicks: 20);

            _engine.ProcessRequest(request);

            Assert.Equal(3, request.Quantity);
        }

        [Fact]
        public void ProcessRequest_NullAccount_LogsErrorAndReturns()
        {
            _settingsMock.SetupGet(s => s.CurrentAccount).Returns((IAccount)null!);
            var request = CreateValidRequest(quantity: 5);

            _engine.ProcessRequest(request);

            _loggerMock.Verify(
                l => l.LogError(It.Is<string>(s => s.Contains("Target account not set"))),
                Times.Once
            );
            Assert.Equal(5, request.Quantity); // unchanged
        }

        [Fact]
        public void ProcessRequest_EOD_NoOverride_LogsErrorAndReturns()
        {
            _settingsMock.SetupGet(s => s.MinAccountBalanceOverride).Returns(0.0);
            _settingsMock.SetupGet(s => s.DrawdownMode).Returns(DrawdownMode.EndOfDay);
            _accountMock.SetupGet(a => a.Id).Returns("TPT123456");
            _accountMock.SetupGet(a => a.Balance).Returns(151_438.25);
            _accountMock.SetupGet(a => a.AdditionalInfo).Returns(new Dictionary<string, string>());

            var request = CreateValidRequest(quantity: 1000, stopDistanceTicks: 20);

            _engine.ProcessRequest(request);

            _loggerMock.Verify(
                l =>
                    l.LogError(
                        It.Is<string>(s =>
                            s.Contains(
                                "End of day drawdown accounts require Minimum Balance Override"
                            )
                        )
                    ),
                Times.Once
            );
            Assert.Equal(1000, request.Quantity);
        }

        #endregion

        #region ProcessRequest ---------------------------------------------

        public static TheoryData<double, Side, double, double, double> ProcessRequestSizingScenarios => new()
        {
            // netPosition, side, requestedQty, stopLossTicks, expectedQty (Max Risk = 150 @ 20 ticks)

            // ENTRIES (NetPos == 0)
            { 0.0, Side.Buy, 1.0, 20.0, 142.0 }, // Magic "Buy 1" -> Upsized to max risk
            { 0.0, Side.Buy, 1000.0, 20.0, 142.0 }, // Oversized Entry -> Capped at max risk

            // ADDING (NetPos > 0)
            { 3.0, Side.Buy, 1.0, 20.0, 139.0 }, // Magic "Buy 1" Top-up -> Upsized to remaining
            { 3.0, Side.Buy, 1000.0, 20.0, 139.0 }, // Oversized Top-up -> Capped at remaining

            // REVERSALS (NetPos opposite of order)
            { 10.0, Side.Sell, 11.0, 20.0, 152.0 }, // Reversal Trigger (>10) -> Upsized to max short (10 + 150)
            { 10.0, Side.Sell, 1000.0, 20.0, 152.0 }, // Oversized Flip -> Capped at max short

            // EXITS (Bypasses risk sizing entirely)
            { 10.0, Side.Sell, 5.0, 20.0, 5.0 }, // Partial Exit WITH Stop Loss -> Passes
            { 10.0, Side.Sell, 5.0, 0.0, 5.0 }, // Partial Exit NO Stop Loss -> Passes
            { 10.0, Side.Sell, 10.0, 0.0, 10.0 }, // Full Exit NO Stop Loss -> Passes
        };

        [Theory]
        [MemberData(nameof(ProcessRequestSizingScenarios))]
        public void ProcessRequest_PositionSizing_CalculatesCorrectQuantity(
            double netPosition, Side side, double requestedQty, double stopLossTicks, double expectedQty)
        {
            _serviceMock
                .Setup(c => c.GetNetPositionQuantity(It.IsAny<IAccount>(), It.IsAny<ISymbol>()))
                .Returns(netPosition);

            // Pass 20 as a fallback just to construct the object, we clear it below if 0
            var request = CreateValidRequest(quantity: requestedQty,
                stopDistanceTicks: stopLossTicks > 0 ? stopLossTicks : 20);
            request.Inner.Side = side;

            // 0 Ticks = Simulate no stop loss attached
            if (stopLossTicks <= 0)
                request.StopLossItems.Clear();

            bool handled = _engine.ProcessRequest(request);

            Assert.False(handled);
            Assert.Equal(expectedQty, request.Quantity);
        }

        [Fact]
        public void ProcessRequest_PositionSizing_AlreadyMaxed_Cancels()
        {
            // Already at max long position - adding more should cancel
            _serviceMock
                .Setup(c => c.GetNetPositionQuantity(It.IsAny<IAccount>(), It.IsAny<ISymbol>()))
                .Returns(150.0);

            var request = CreateValidRequest(quantity: 10, stopDistanceTicks: 20);
            request.Inner.Side = Side.Buy;

            bool handled = _engine.ProcessRequest(request);

            Assert.True(handled);
        }

        [Fact]
        public void ProcessRequest_Cancels_NotEnoughForOneContact()
        {
            _accountMock.SetupGet(a => a.Balance).Returns(100.0);
            // Risk $10. Stop 3pts ($15/contract). Size = 10/15 = 0.
            var request = CreateValidRequest(quantity: 1, stopDistanceTicks: 15);

            bool handled = _engine.ProcessRequest(request);

            Assert.True(handled);

            // Verify Log
            _loggerMock.Verify(
                l => l.LogInfo(It.Is<string>(s => s.Contains("Insufficient risk budget"))),
                Times.Once
            );
        }

        [Fact]
        public void ProcessRequest_Cancels_WhenNoStopLossReject()
        {
            _settingsMock
                .SetupGet(s => s.MissingStopLossAction)
                .Returns(MissingStopLossAction.Reject);

            var request = CreateValidRequest(quantity: 10, stopDistanceTicks: 20);
            request.StopLossItems.Clear();

            bool handled = _engine.ProcessRequest(request);

            Assert.True(handled);
            _loggerMock.Verify(
                l => l.LogInfo(It.Is<string>(s => s.Contains("cancelled: stop loss required"))),
                Times.Once
            );
            _loggerMock.Verify(
                l => l.LogInfo(It.Is<string>(s => s.Contains("Insufficient risk budget"))),
                Times.Never
            );
        }

        [Fact]
        public void ProcessRequest_Ignores_WhenNoStopLossIgnore()
        {
            _settingsMock
                .SetupGet(s => s.MissingStopLossAction)
                .Returns(MissingStopLossAction.Ignore);

            var request = CreateValidRequest(quantity: 10, stopDistanceTicks: 20);
            request.StopLossItems.Clear();

            _engine.ProcessRequest(request);

            Assert.Equal(10, request.Quantity);
            _loggerMock.Verify(
                // Updated the log string to match the engine
                l => l.LogInfo(It.Is<string>(s => s.Contains("bypassing risk math"))),
                Times.Once
            );
        }

        [Fact]
        public void ProcessRequest_HugeStopLoss_ResultsInZeroQuantity()
        {
            _accountMock.SetupGet(a => a.Id).Returns("PersonalAccount");
            _accountMock.SetupGet(a => a.Balance).Returns(10_000); // Risk 10% = $1,000

            // User sets a massive stop loss (e.g., 500 points on ES = 2000 ticks)
            // 2000 ticks * $5 = $10,000 risk per contract.
            // Budget is only $1,000.
            // Result: 0.1 contracts -> 0.
            var request = CreateValidRequest(quantity: 1, stopDistanceTicks: 2000);

            bool handled = _engine.ProcessRequest(request);

            Assert.True(handled);
            _loggerMock.Verify(
                l => l.LogInfo(It.Is<string>(s => s.Contains("Insufficient risk budget"))),
                Times.Once
            );
        }

        [Fact]
        public void ProcessRequest_DoesNothing_WhenNotPlaceOrder()
        {
            var nonPlaceRequest = new SomeOtherRequestParameters(); // any non‑PlaceOrder type

            _engine.ProcessRequest(nonPlaceRequest);

            // No changes expected – no exception must be thrown
        }

        [Fact]
        public void ProcessRequest_LogsEnforceInfo_WhenQuantityAdjusted()
        {
            // Quantity is 1 -> should be changed to 75 by the strategy
            var request = CreateValidRequest(quantity: 1, stopDistanceTicks: 40);

            _engine.ProcessRequest(request);

            Assert.Equal(72, request.Quantity);
            _loggerMock.Verify(
                l => l.LogInfo(It.Is<string>(msg => msg.Contains("Changed request"))),
                Times.Once
            );
        }

        [Fact]
        public void ProcessRequest_Logs_WhenRequestAlreadyProcessed()
        {
            var request = CreateValidRequest(quantity: 123, stopDistanceTicks: 40);
            // process request once, so we track request id as processed
            _engine.ProcessRequest(request);

            request.Quantity = 456;
            _engine.ProcessRequest(request);

            Assert.Equal(456, request.Quantity); // passed through size
            _loggerMock.Verify(
                l =>
                    l.LogVerbose(
                        It.Is<string>(s =>
                            s.Contains("has already been processed - passing through unchanged")
                        )
                    ),
                Times.Once
            );
        }

        [Fact]
        public void ProcessRequest_HydratesWrapperProperties_FromInnerSdkObject()
        {
            // Create a "Raw" SDK parameter object (simulating what Quantower sends)
            // We intentionally leave Account/Symbol null to test null-safety of the wrapper
            var innerParams = new PlaceOrderRequestParameters { Quantity = 10, Price = 5000 };

            // Pass it through the Factory
            var wrapper = (PlaceOrderRequestParametersWrapper)
                RequestParametersWrapper.Create(innerParams);

            // Properties should NOT be null (Wrapped safely)
            Assert.NotNull(wrapper.Account);
            Assert.NotNull(wrapper.Symbol);

            // Types should be our Wrappers
            Assert.IsType<AccountWrapper>(wrapper.Account);
            Assert.IsType<SymbolWrapper>(wrapper.Symbol);

            // Data integrity
            Assert.Equal(innerParams.RequestId, wrapper.RequestId);
            Assert.Equal(5000, wrapper.Price);

            // Verify modifying the wrapper updates the inner SDK object
            wrapper.Quantity = 50;
            Assert.Equal(50, innerParams.Quantity);
        }

        [Fact]
        public void ProcessRequest_Place_HydratesWrapperCorrectly()
        {
            IRequestParameters? capturedWrapper = null;
            var engineMock = new Mock<StrategyEngine>(_contextMock.Object) { CallBase = true };

            // Capture the wrapper, don't execute the real method
            engineMock
                .Setup(e => e.ProcessRequest(It.IsAny<IRequestParameters>()))
                .Callback<IRequestParameters>(p => capturedWrapper = p)
                .Returns(false);

            var sdkParams = new PlaceOrderRequestParameters
            {
                Quantity = 123,
                Price = 5432,
                OrderTypeId = OrderType.Limit,
                Side = Side.Buy,
            };

            engineMock.Object.ProcessRequest(sdkParams);

            // Verify hydration
            Assert.NotNull(capturedWrapper);
            Assert.IsType<PlaceOrderRequestParametersWrapper>(capturedWrapper);

            var wrapper = (PlaceOrderRequestParametersWrapper)capturedWrapper;
            Assert.Equal(123, wrapper.Quantity);
            Assert.Equal(5432, wrapper.Price);
            Assert.Equal(OrderType.Limit, wrapper.OrderTypeId);
            Assert.Equal(Side.Buy, wrapper.Side);
        }

        [Fact]
        public void ProcessRequest_Modify_HydratesWrapperCorrectly()
        {
            IRequestParameters? capturedWrapper = null;
            var engineMock = new Mock<StrategyEngine>(_contextMock.Object) { CallBase = true };

            // Capture the wrapper, don't execute the real method
            engineMock
                .Setup(e => e.ProcessRequest(It.IsAny<IRequestParameters>()))
                .Callback<IRequestParameters>(p => capturedWrapper = p)
                .Returns(false);

            var sdkParams = new ModifyOrderRequestParameters
            {
                Quantity = 123,
                Price = 5432,
                OrderTypeId = OrderType.Limit,
                Side = Side.Buy,
            };

            engineMock.Object.ProcessRequest(sdkParams);

            // Verify hydration
            Assert.NotNull(capturedWrapper);
            Assert.IsType<ModifyOrderRequestParametersWrapper>(capturedWrapper);

            var wrapper = (ModifyOrderRequestParametersWrapper)capturedWrapper;
            Assert.Equal(123, wrapper.Quantity);
            Assert.Equal(5432, wrapper.Price);
            Assert.Equal(OrderType.Limit, wrapper.OrderTypeId);
            Assert.Equal(Side.Buy, wrapper.Side);
        }

        [Fact]
        public void ProcessRequest_ModifyOrder_CalculatesRiskCorrectly()
        {
            var request = CreateModifyWrapper(
                accountId: "Static", balance: 150_000, orderId: "order67", quantity: 100,
                stopLossItems: [SlTpHolder.CreateSL(20, PriceMeasurement.Offset)],
                takeProfitItems: [SlTpHolder.CreateTP(20, PriceMeasurement.Offset)]
            );

            // Capture the replacement params from CancelReplace
            IPlaceOrderRequestParameters? capturedReplacement = null;
            _serviceMock
                .Setup(s => s.CancelReplace(It.IsAny<string>(), It.IsAny<IPlaceOrderRequestParameters>()))
                .Callback<string, IPlaceOrderRequestParameters>((_, p) => capturedReplacement = p);

            bool handled = _engine.ProcessRequest(request);

            // Original modify is suppressed via the Handled flag on the event args
            Assert.True(handled);

            // CancelReplace fired on the correct order
            _serviceMock.Verify(
                s => s.CancelReplace(
                    It.Is<string>(id => id == "order67"),
                    It.IsAny<IPlaceOrderRequestParameters>()
                ),
                Times.Once
            );

            // Balance 150k, Risk 10% = $15k
            // MES: (20 ticks stop + 1 tick slip) * $5 + $0.50 round-trip comm = $105.50/contract
            // 15000 / 105.50 = 142.18 -> 142 contracts
            Assert.NotNull(capturedReplacement);
            Assert.Equal(142, capturedReplacement.Quantity);
        }

        [Fact]
        public void ProcessRequest_ModifyOrder_ReplacementIsNotDoubleProcessed()
        {
            var request = CreateModifyWrapper(
                accountId: "Static", balance: 150_000, orderId: "order67", quantity: 100,
                stopLossItems: [SlTpHolder.CreateSL(20, PriceMeasurement.Offset)],
                takeProfitItems: [SlTpHolder.CreateTP(20, PriceMeasurement.Offset)]
            );

            // Capture the replacement params from CancelReplace
            IPlaceOrderRequestParameters? capturedReplacement = null;
            _serviceMock
                .Setup(s => s.CancelReplace(It.IsAny<string>(), It.IsAny<IPlaceOrderRequestParameters>()))
                .Callback<string, IPlaceOrderRequestParameters>((_, p) => capturedReplacement = p);

            _engine.ProcessRequest(request);

            Assert.NotNull(capturedReplacement);

            // Simulate Core.NewRequest re-firing for the replacement order.
            // The replacement's quantity must pass through unchanged (not re-sized).
            double originalQty = capturedReplacement.Quantity;
            _engine.ProcessRequest(capturedReplacement);

            Assert.Equal(originalQty, capturedReplacement.Quantity);
            _loggerMock.Verify(
                l => l.LogVerbose(It.Is<string>(s =>
                    s.Contains("has already been processed"))),
                Times.Once
            );
        }

        [Fact]
        public void ProcessRequest_ModifyOrder_NoChange_PassesThrough()
        {
            // Modify whose qty/SL/TP match the existing working order -> Rithmic does
            // an in-place modify (no cancel-replace, no margin race), so we pass it
            // through to Quantower untouched.
            _accountMock.SetupGet(a => a.Id).Returns("Static");
            var requestMock = new Mock<IModifyOrderRequestParameters>();

            requestMock.SetupGet(r => r.RequestId).Returns(99999);
            requestMock.SetupGet(r => r.Account).Returns(_accountMock.Object);
            requestMock.SetupGet(r => r.Symbol).Returns(_symbolMock.Object);
            requestMock.SetupGet(r => r.Price).Returns(_symbolMock.Object.Last);
            requestMock.SetupGet(r => r.OrderId).Returns("order88");
            requestMock.SetupGet(r => r.OrderTypeId).Returns(OrderType.Limit);

            var slList = new List<SlTpHolder> { SlTpHolder.CreateSL(20, PriceMeasurement.Offset) };
            requestMock.SetupGet(r => r.StopLossItems).Returns(slList);

            var tpList = new List<SlTpHolder> { SlTpHolder.CreateTP(20, PriceMeasurement.Offset) };
            requestMock.SetupGet(r => r.TakeProfitItems).Returns(tpList);

            // Calculated qty for SL=20 / balance=150k = 142
            requestMock.SetupProperty(r => r.Quantity, 142.0);

            // Existing order on the platform matches the modify exactly
            _serviceMock
                .Setup(s => s.FindOrder("order88"))
                .Returns(CreateExistingOrder(
                    totalQuantity: 142,
                    sl: SlTpHolder.CreateSL(20, PriceMeasurement.Offset),
                    tp: SlTpHolder.CreateTP(20, PriceMeasurement.Offset)
                ));

            bool handled = _engine.ProcessRequest(requestMock.Object);

            _serviceMock.Verify(
                s => s.CancelReplace(It.IsAny<string>(), It.IsAny<IPlaceOrderRequestParameters>()),
                Times.Never
            );

            // Must NOT be handled -- let Quantower route natively
            Assert.False(handled);

            // Quantity must NOT be zeroed -- request passes through unchanged
            Assert.Equal(142, requestMock.Object.Quantity);

            _loggerMock.Verify(
                l => l.LogVerbose(It.Is<string>(s => s.Contains("Pass-through modify"))),
                Times.Once
            );
        }

        [Fact]
        public void ProcessRequest_ModifyOrder_TpChanged_CancelReplaces()
        {
            // Modify whose TP differs from the existing working order's TP -> Rithmic
            // would internally cancel-replace and could hit the RMS margin race.
            // Take it over with our own Cancel + wait + Place.
            var request = CreateModifyWrapper(
                accountId: "Static", balance: 150_000, orderId: "order99", quantity: 142,
                stopLossItems: [SlTpHolder.CreateSL(20, PriceMeasurement.Offset)],
                takeProfitItems: [SlTpHolder.CreateTP(40, PriceMeasurement.Offset)]
            );

            _serviceMock
                .Setup(s => s.FindOrder("order99"))
                .Returns(CreateExistingOrder(
                    totalQuantity: 142,
                    sl: SlTpHolder.CreateSL(20, PriceMeasurement.Offset),
                    tp: SlTpHolder.CreateTP(20, PriceMeasurement.Offset) // existing TP=20, modify TP=40
                ));

            IPlaceOrderRequestParameters? capturedReplacement = null;
            _serviceMock
                .Setup(s => s.CancelReplace(It.IsAny<string>(), It.IsAny<IPlaceOrderRequestParameters>()))
                .Callback<string, IPlaceOrderRequestParameters>((_, p) => capturedReplacement = p);

            bool handled = _engine.ProcessRequest(request);

            _serviceMock.Verify(
                s => s.CancelReplace(
                    It.Is<string>(id => id == "order99"),
                    It.IsAny<IPlaceOrderRequestParameters>()
                ),
                Times.Once
            );
            Assert.NotNull(capturedReplacement);
            Assert.Equal(142, capturedReplacement.Quantity);
            Assert.Single(capturedReplacement.TakeProfitItems);
            Assert.Equal(40, capturedReplacement.TakeProfitItems[0].Price);

            // Original modify is suppressed
            Assert.True(handled);
        }

        [Fact]
        public void ProcessRequest_ModifyOrder_SlChanged_CancelReplaces()
        {
            // Mirror of TP-changed: SL offset differs -> cancel-replace.
            // Use SL=20 in the modify so risk-calculated qty stays at 142 (matches existing).
            var request = CreateModifyWrapper(
                accountId: "Static", balance: 150_000, orderId: "order100", quantity: 142,
                stopLossItems: [SlTpHolder.CreateSL(20, PriceMeasurement.Offset)],
                takeProfitItems: [SlTpHolder.CreateTP(40, PriceMeasurement.Offset)]
            );

            _serviceMock
                .Setup(s => s.FindOrder("order100"))
                .Returns(CreateExistingOrder(
                    totalQuantity: 142,
                    sl: SlTpHolder.CreateSL(15, PriceMeasurement.Offset), // existing SL=15, modify SL=20
                    tp: SlTpHolder.CreateTP(40, PriceMeasurement.Offset)
                ));

            IPlaceOrderRequestParameters? capturedReplacement = null;
            _serviceMock
                .Setup(s => s.CancelReplace(It.IsAny<string>(), It.IsAny<IPlaceOrderRequestParameters>()))
                .Callback<string, IPlaceOrderRequestParameters>((_, p) => capturedReplacement = p);

            bool handled = _engine.ProcessRequest(request);

            _serviceMock.Verify(
                s => s.CancelReplace(
                    It.Is<string>(id => id == "order100"),
                    It.IsAny<IPlaceOrderRequestParameters>()
                ),
                Times.Once
            );
            Assert.NotNull(capturedReplacement);
            Assert.Single(capturedReplacement.StopLossItems);
            Assert.Equal(20, capturedReplacement.StopLossItems[0].Price);

            Assert.True(handled);
        }

        private static IOrder CreateExistingOrder(
            double totalQuantity,
            SlTpHolder sl,
            SlTpHolder tp
        )
        {
            var orderMock = new Mock<IOrder>();
            orderMock.SetupGet(o => o.TotalQuantity).Returns(totalQuantity);
            orderMock.SetupGet(o => o.StopLossItems)
                .Returns(sl == null ? Array.Empty<SlTpHolder>() : [sl]);
            orderMock.SetupGet(o => o.TakeProfitItems)
                .Returns(tp == null ? Array.Empty<SlTpHolder>() : [tp]);
            return orderMock.Object;
        }

        [Fact]
        public void ProcessRequest_ModifyOrder_SLTooWide_CancelsWithoutReplace()
        {
            _accountMock.SetupGet(a => a.Id).Returns("Static");
            _accountMock.SetupGet(a => a.Balance).Returns(100.0); // Tiny balance

            var requestMock = new Mock<IModifyOrderRequestParameters>();
            requestMock.SetupGet(r => r.RequestId).Returns(99999);
            requestMock.SetupGet(r => r.Account).Returns(_accountMock.Object);
            requestMock.SetupGet(r => r.Symbol).Returns(_symbolMock.Object);
            requestMock.SetupGet(r => r.Price).Returns(_symbolMock.Object.Last);
            requestMock.SetupGet(r => r.OrderId).Returns("order-to-cancel");
            requestMock.SetupGet(r => r.OrderTypeId).Returns(OrderType.Limit);

            // 500 tick SL = $2500 risk per contract, but only $10 budget (10% of $100)
            var slList = new List<SlTpHolder> { SlTpHolder.CreateSL(500, PriceMeasurement.Offset) };
            requestMock.SetupGet(r => r.StopLossItems).Returns(slList);
            requestMock.SetupProperty(r => r.Quantity, 10.0);

            bool handled = _engine.ProcessRequest(requestMock.Object);

            Assert.True(handled);
            _serviceMock.Verify(
                s => s.Cancel(It.Is<string>(id => id == "order-to-cancel")),
                Times.Once
            );
            _serviceMock.Verify(
                s => s.CancelReplace(It.IsAny<string>(), It.IsAny<IPlaceOrderRequestParameters>()),
                Times.Never
            );
            _loggerMock.Verify(
                l =>
                    l.LogInfo(
                        It.Is<string>(s =>
                            s.Contains("SL too wide") && s.Contains("order-to-cancel")
                        )
                    ),
                Times.Once
            );
        }

        [Theory]
        [InlineData(double.PositiveInfinity)]
        [InlineData(double.NegativeInfinity)]
        [InlineData(double.NaN)]
        public void ProcessRequest_NoTickCost_LogsErrorAndCancels(double tickCost)
        {
            _symbolMock.Setup(s => s.GetTickCost(It.IsAny<double>())).Returns(tickCost);
            var request = CreateValidRequest(quantity: 5, stopDistanceTicks: 20);

            bool handled = _engine.ProcessRequest(request);

            _loggerMock.Verify(
                l => l.LogError(It.Is<string>(s => s.Contains("tick value unavailable"))),
                Times.Once
            );
            Assert.True(handled);
        }

        [Theory]
        // (sizeCap, symbolId, netPosition, expectedQty, expectCapLog)
        // calculatedSize = 150 (balance $150k, risk 10%, stop 20 ticks * $5/tick)

        // Cap disabled
        [InlineData(0, "MNQ", 0, 142, false)] // Micro, disabled -> uncapped
        [InlineData(0, "NQ", 0, 136, false)] // Mini, disabled -> uncapped

        // Cap below calculatedSize
        [InlineData(50, "MNQ", 0, 50, true)] // Micro, cap hit -> clamped
        [InlineData(50, "NQ", 0, 50, true)] // Mini, cap hit -> clamped

        // Cap above calculatedSize
        [InlineData(200, "MNQ", 0, 142, false)] // Micro, cap not hit -> uncapped

        // Adding off capped size: cap=10, position=7 -> remaining=3
        [InlineData(10, "MNQ", 7, 3, true)]
        public void ProcessRequest_MaxContractsCap_Scenarios(
            int sizeCap,
            string symbolName,
            double netPosition,
            double expectedQty,
            bool expectCapLog)
        {
            _settingsMock.SetupGet(s => s.MaxContractsMicro)
                .Returns(symbolName.StartsWith("M") ? sizeCap : 0);
            _settingsMock.SetupGet(s => s.MaxContractsMini)
                .Returns(symbolName.StartsWith("M") ? 0 : sizeCap);
            _symbolMock.SetupGet(s => s.Name).Returns(symbolName);

            _serviceMock
                .Setup(c => c.GetNetPositionQuantity(It.IsAny<IAccount>(), It.IsAny<ISymbol>()))
                .Returns(netPosition);

            var request = CreateValidRequest(quantity: 1000, stopDistanceTicks: 20);

            bool handled = _engine.ProcessRequest(request);

            Assert.False(handled);
            Assert.Equal(expectedQty, request.Quantity);
            _loggerMock.Verify(
                l => l.LogInfo(It.Is<string>(s => s.Contains("Capping calculatedSize"))),
                expectCapLog ? Times.Once() : Times.Never()
            );
        }

        [Fact]
        public void ProcessRequest_MaxContractsCap_AlreadyAtCap_Cancels()
        {
            // Cap=10, already long 10 -> remaining capacity 0 -> cancel
            _settingsMock.SetupGet(s => s.MaxContractsMicro).Returns(10);
            _settingsMock.SetupGet(s => s.MaxContractsMini).Returns(0);
            _symbolMock.SetupGet(s => s.Name).Returns("MNQ");

            _serviceMock
                .Setup(c => c.GetNetPositionQuantity(It.IsAny<IAccount>(), It.IsAny<ISymbol>()))
                .Returns(10.0);

            var request = CreateValidRequest(quantity: 1000, stopDistanceTicks: 20);

            bool handled = _engine.ProcessRequest(request);

            Assert.True(handled);
            _loggerMock.Verify(
                l => l.LogInfo(It.Is<string>(s => s.Contains("Capping calculatedSize"))),
                Times.Once
            );
        }

        [Fact]
        public void ProcessRequest_MaxContractsCap_AllowsFullReversal()
        {

            _settingsMock.SetupGet(s => s.MaxContractsMicro).Returns(10);
            _symbolMock.SetupGet(s => s.Name).Returns("MNQ");

            // Currently Long 5
            _serviceMock
                .Setup(c => c.GetNetPositionQuantity(It.IsAny<IAccount>(), It.IsAny<ISymbol>()))
                .Returns(5.0);

            // User tries to Reverse by Selling 20. 
            var request = CreateValidRequest(quantity: 20, stopDistanceTicks: 20);
            request.Inner.Side = Side.Sell; // Reversal direction

            _engine.ProcessRequest(request);

            // Assert: Max allowed should be 5 (to close long) + 10 (max short cap) = 15.
            Assert.Equal(15, request.Quantity);
        }

        [Fact]
        public void ProcessRequest_IgnoreMissingStopLoss_StillEnforcesMaxCap()
        {
            // Set to Ignore and a hard cap of 10
            _settingsMock.SetupGet(s => s.MissingStopLossAction).Returns(MissingStopLossAction.Ignore);
            _settingsMock.SetupGet(s => s.MaxContractsMicro).Returns(10);
            _symbolMock.SetupGet(s => s.Name).Returns("MNQ");

            // User sends 50 lots with NO stop loss
            var request = CreateValidRequest(quantity: 50, stopDistanceTicks: 20);
            request.StopLossItems.Clear();

            _engine.ProcessRequest(request);

            // The Ignore setting bypassed risk, but the Cap clamped it down to 10
            Assert.Equal(10, request.Quantity);

            _loggerMock.Verify(l => l.LogInfo(It.Is<string>(s => s.Contains("bypassing risk math"))), Times.Once);
            _loggerMock.Verify(l => l.LogInfo(It.Is<string>(s => s.Contains("Capping calculatedSize"))), Times.Once);
        }

        // Default test fixture produces idealSize=142 (positionRisk=15000, cost=$105.50).
        // effectiveHysteresis = 1.0 * 10 / 100 = 0.10.
        // bufferedRaw = 15000 / 1.10 / 105.50 = 129.27 -> bufferedSize = 129.

        [Fact]
        public void ProcessRequest_HysteresisDisabled_BehavesLikeNaiveSizing()
        {
            _settingsMock.SetupGet(s => s.HysteresisLosses).Returns(0.0);
            _settingsMock.SetupGet(s => s.HysteresisMaxContracts).Returns(0);
            _serviceMock
                .Setup(s => s.GetLastTradedSize(It.IsAny<IAccount>(), It.IsAny<ISymbol>()))
                .Returns(0);

            var request = CreateValidRequest(quantity: 1, stopDistanceTicks: 20);
            _engine.ProcessRequest(request);

            Assert.Equal(142, request.Quantity);
            _loggerMock.Verify(
                l => l.LogInfo(It.Is<string>(s => s.Contains("Hysteresis:"))),
                Times.Never
            );
        }

        [Fact]
        public void ProcessRequest_HysteresisEnabled_SizeUpDelayedByBuffer()
        {
            _settingsMock.SetupGet(s => s.HysteresisLosses).Returns(1.0);
            _settingsMock.SetupGet(s => s.HysteresisMaxContracts).Returns(200);
            _serviceMock
                .Setup(s => s.GetLastTradedSize(It.IsAny<IAccount>(), It.IsAny<ISymbol>()))
                .Returns(141);

            var request = CreateValidRequest(quantity: 1, stopDistanceTicks: 20);
            _engine.ProcessRequest(request);

            // ideal=142, lastTradedSize=141 -> Math.Max(bufferedSize=129, 141) = 141.
            Assert.Equal(141, request.Quantity);
            _loggerMock.Verify(
                l => l.LogInfo(It.Is<string>(s =>
                    s.Contains("Hysteresis:")
                    && s.Contains("lastTradedSize=141")
                    && s.Contains("ideal=142")
                    && s.Contains("-> 141"))),
                Times.Once
            );
        }

        [Fact]
        public void ProcessRequest_HysteresisEnabled_LastTradedEqualsIdeal_NoBuffering()
        {
            _settingsMock.SetupGet(s => s.HysteresisLosses).Returns(1.0);
            _settingsMock.SetupGet(s => s.HysteresisMaxContracts).Returns(200);
            _serviceMock
                .Setup(s => s.GetLastTradedSize(It.IsAny<IAccount>(), It.IsAny<ISymbol>()))
                .Returns(142);

            var request = CreateValidRequest(quantity: 1, stopDistanceTicks: 20);
            _engine.ProcessRequest(request);

            Assert.Equal(142, request.Quantity);
            _loggerMock.Verify(
                l => l.LogInfo(It.Is<string>(s => s.Contains("Hysteresis:"))),
                Times.Never
            );
        }

        [Fact]
        public void ProcessRequest_HysteresisEnabled_SizeDownIsImmediate()
        {
            _settingsMock.SetupGet(s => s.HysteresisLosses).Returns(1.0);
            _settingsMock.SetupGet(s => s.HysteresisMaxContracts).Returns(300);
            _serviceMock
                .Setup(s => s.GetLastTradedSize(It.IsAny<IAccount>(), It.IsAny<ISymbol>()))
                .Returns(200);

            var request = CreateValidRequest(quantity: 1, stopDistanceTicks: 20);
            _engine.ProcessRequest(request);

            // ideal=142, lastTradedSize=200 > ideal -> immediate size-down to 142.
            Assert.Equal(142, request.Quantity);
            _loggerMock.Verify(
                l => l.LogInfo(It.Is<string>(s => s.Contains("Hysteresis:"))),
                Times.Never
            );
        }

        [Fact]
        public void ProcessRequest_HysteresisMaxContracts_BypassesBufferAboveCap()
        {
            _settingsMock.SetupGet(s => s.HysteresisLosses).Returns(1.0);
            _settingsMock.SetupGet(s => s.HysteresisMaxContracts).Returns(5);
            _serviceMock
                .Setup(s => s.GetLastTradedSize(It.IsAny<IAccount>(), It.IsAny<ISymbol>()))
                .Returns(6);

            var request = CreateValidRequest(quantity: 1, stopDistanceTicks: 20);
            _engine.ProcessRequest(request);

            // lastTradedSize=6 > cap=5 -> bypass, returns idealSize=142.
            Assert.Equal(142, request.Quantity);
            _loggerMock.Verify(
                l => l.LogInfo(It.Is<string>(s => s.Contains("Hysteresis:"))),
                Times.Never
            );
        }

        [Fact]
        public void ProcessRequest_Hysteresis_QueriesLastTradedSizeWithRequestAccountAndSymbol()
        {
            _settingsMock.SetupGet(s => s.HysteresisLosses).Returns(1.0);
            _settingsMock.SetupGet(s => s.HysteresisMaxContracts).Returns(200);
            _serviceMock
                .Setup(s => s.GetLastTradedSize(It.IsAny<IAccount>(), It.IsAny<ISymbol>()))
                .Returns(0);

            var request = CreateValidRequest(quantity: 1, stopDistanceTicks: 20);
            _engine.ProcessRequest(request);

            _serviceMock.Verify(
                s => s.GetLastTradedSize(
                    It.Is<IAccount>(a => a.Id == _accountMock.Object.Id),
                    It.Is<ISymbol>(sym => sym.Id == _symbolMock.Object.Id)),
                Times.Once
            );
        }

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public void ReportCompletedRequest_OnlyReportsPlacedOrder_OnSuccess(bool success)
        {
            var placeParams = new PlaceOrderRequestParameters();
            object result = success
                ? TradingOperationResult.CreateSuccess(placeParams.RequestId, "ok")
                : TradingOperationResult.CreateError(placeParams.RequestId, "bad input");

            _engine.ReportCompletedRequest(placeParams, result);

            _serviceMock.Verify(
                s => s.ReportPlacedOrder(placeParams.RequestId),
                success ? Times.Once() : Times.Never()
            );
        }

        #endregion

        #region Helpers ---------------------------------------------------

        private PlaceOrderRequestParametersWrapper CreateValidRequest(
            double quantity,
            double stopDistanceTicks = 20,
            double profitDistanceTicks = 40
        )
        {
            double currentPrice = _symbolMock.Object.Last;
            var slHolder = SlTpHolder.CreateSL(stopDistanceTicks, PriceMeasurement.Offset);
            var tpHolder = SlTpHolder.CreateTP(profitDistanceTicks, PriceMeasurement.Offset);

            return new PlaceOrderRequestParametersWrapper
            {
                Quantity = quantity,
                Account = _accountMock.Object,
                Symbol = _symbolMock.Object,
                Price = currentPrice,
                StopLossItems = [slHolder],
                TakeProfitItems = [tpHolder],
                OrderTypeId = OrderType.Limit,
            };
        }

        #endregion
    }

    public class SomeOtherRequestParameters : IRequestParameters
    {
        public long RequestId { get; init; } = 0;
        public CancellationToken CancellationToken { get; set; } = CancellationToken.None;
    }
}
