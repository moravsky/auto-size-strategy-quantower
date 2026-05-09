using Moq;
using TradingPlatform.BusinessLayer;

namespace AutoSizeStrategy.Test
{
    public class TradingServiceTests : IDisposable
    {
        private readonly Mock<IStrategyLogger> _loggerMock;
        private readonly TradingService _service;

        public TradingServiceTests()
        {
            _loggerMock = new Mock<IStrategyLogger>();
            _service = new TradingService(_loggerMock.Object);
        }

        [Fact]
        public async Task Place_Timeout_Logs()
        {
            const long expectedRequestId = 123456789L;
            var requestMock = new Mock<IPlaceOrderRequestParameters>();

            // Setup a counter and a signal
            int sendCallCount = 0;
            var thirdCallReached = new TaskCompletionSource<bool>();

            requestMock.SetupGet(r => r.RequestId).Returns(expectedRequestId);
            // Simulate persistent failure to trigger the final timeout log
            _ = requestMock
                .Setup(r => r.Send())
                .Callback(() =>
                {
                    sendCallCount++;
                    if (sendCallCount == 4)
                        thirdCallReached.TrySetResult(true);
                })
                .Returns(TradingOperationResult.CreateError(expectedRequestId, "No liquidity"));

            _service.Place(requestMock.Object);

            // We must wait for retries to exhaust (Initial 400ms -> 800ms -> 1600ms + jitters)
            var completedTask = await Task.WhenAny(thirdCallReached.Task, Task.Delay(10000));
            Assert.True(completedTask == thirdCallReached.Task, "Timed out waiting for 3rd retry");
            // Verify the ID was actually retrieved from the request object
            requestMock.VerifyGet(r => r.RequestId, Times.AtLeastOnce);

            // Verify Send was called exactly 4 times (1 + MaxRetries)
            requestMock.Verify(r => r.Send(), Times.Exactly(4));

            // Verify the log contains the EXACT RequestId and operation name
            _loggerMock.Verify(
                l =>
                    l.LogError(
                        It.Is<string>(s =>
                            s.Contains("PlaceRequest")
                            && s.Contains(expectedRequestId.ToString())
                            && s.Contains("timed out")
                        )
                    ),
                Times.Once
            );
        }

        [Fact]
        public async Task Cancel_ChecksStatus_AndDoesNotExecuteIfClosed()
        {
            var orderMock = new Mock<IOrder>();
            orderMock.SetupGet(o => o.Id).Returns("ALREADY-CLOSED");
            orderMock.SetupGet(o => o.Status).Returns(OrderStatus.Cancelled); // Already closed

            _service.Cancel(orderMock.Object);
            await Task.Delay(1000);

            orderMock.VerifyGet(o => o.Status, Times.AtLeastOnce);
            orderMock.Verify(o => o.Cancel(), Times.Never);
        }

        [Fact]
        public async Task CancelReplace_FullWorkflow_CompletesSuccessfully()
        {
            const string originalOrderId = "order1";
            const long newRequestId = 101010L;

            // 1. Create signals for the specific background events
            var cancelCalledTcs = new TaskCompletionSource<bool>();
            var sendCalledTcs = new TaskCompletionSource<bool>();

            var orderMock = new Mock<IOrder>();
            orderMock.SetupGet(o => o.Id).Returns(originalOrderId);
            orderMock.SetupGet(o => o.Status).Returns(OrderStatus.Opened);

            // Signal the test thread the moment Cancel() is actually invoked
            orderMock
                .Setup(o => o.Cancel())
                .Callback(() => cancelCalledTcs.TrySetResult(true))
                .Returns(TradingOperationResult.CreateSuccess(123, originalOrderId));

            var newParamsMock = new Mock<IPlaceOrderRequestParameters>();
            newParamsMock.SetupGet(p => p.Quantity).Returns(67);
            newParamsMock.SetupGet(p => p.RequestId).Returns(newRequestId);

            // Signal the test thread the moment Send() is invoked
            newParamsMock
                .Setup(p => p.Send())
                .Callback(() => sendCalledTcs.TrySetResult(true))
                .Returns(TradingOperationResult.CreateSuccess(newRequestId, originalOrderId));

            _service.CancelReplace(orderMock.Object, newParamsMock.Object);

            // Wait for the initial Cancel() to be triggered by the background task
            // This ensures the order is actually being tracked before we report it cancelled.
            await cancelCalledTcs.Task;

            // Simulate the platform event
            _service.ReportCancelledOrder(originalOrderId);

            // Wait for the subsequent Send() to be invoked (with a safety timeout)
            var completedTask = await Task.WhenAny(sendCalledTcs.Task, Task.Delay(5000));

            // Assert
            Assert.True(completedTask == sendCalledTcs.Task, "Timed out waiting for p.Send()");
            orderMock.Verify(o => o.Cancel(), Times.Once);
            newParamsMock.Verify(p => p.Send(), Times.Once);
        }

        [Fact]
        public async Task CancelReplace_TimeoutOnSpecificId_Logs()
        {
            const string targetId = "STUCK-ID-67";
            var orderMock = new Mock<IOrder>();
            orderMock.SetupGet(o => o.Id).Returns(targetId);
            orderMock.SetupGet(o => o.Status).Returns(OrderStatus.Opened);

            var newParams = new Mock<IPlaceOrderRequestParameters>();
            _service.CancelReplace(orderMock.Object, newParams.Object);

            // We wait longer than the default 5s TrackingSet timeout
            await Task.Delay(6000);

            // Verify that the error message explicitly names the stuck order
            _loggerMock.Verify(
                l =>
                    l.LogError(
                        It.Is<string>(s =>
                            s.Contains("CancelReplace")
                            && s.Contains("Timeout")
                            && s.Contains(targetId)
                        )
                    ),
                Times.Once
            );

            // Verify the new order was never placed
            newParams.Verify(p => p.Send(), Times.Never);
        }

        [Fact]
        public async Task CancelReplace_ZeroQuantity_CancelsButDoesNotPlace()
        {
            var cancelCalledTcs = new TaskCompletionSource<bool>();

            var orderMock = new Mock<IOrder>();
            orderMock.SetupGet(o => o.Id).Returns("order-zero-qty");
            orderMock.SetupGet(o => o.Status).Returns(OrderStatus.Opened);
            orderMock
                .Setup(o => o.Cancel())
                .Callback(() => cancelCalledTcs.TrySetResult(true))
                .Returns(TradingOperationResult.CreateSuccess(123, "order-zero-qty"));

            var newParamsMock = new Mock<IPlaceOrderRequestParameters>();
            newParamsMock.SetupGet(p => p.Quantity).Returns(0.0);
            newParamsMock.SetupGet(p => p.RequestId).Returns(555L);

            _service.CancelReplace(orderMock.Object, newParamsMock.Object);

            await cancelCalledTcs.Task;
            _service.ReportCancelledOrder("order-zero-qty");

            await Task.Delay(500);

            orderMock.Verify(o => o.Cancel(), Times.Once);
            newParamsMock.Verify(p => p.Send(), Times.Never);
        }

        [Fact]
        public void Dispose_CleanlyStopsAllActivity()
        {
            var loggerMock = new Mock<IStrategyLogger>();
            var localService = new TradingService(loggerMock.Object);

            localService.Dispose();

            // No background tasks should trigger logs after disposal
            loggerMock.VerifyNoOtherCalls();
        }

        [Theory]
        [InlineData(1)]
        [InlineData(2)]
        public async Task Cancel_Aborts_WhenStatusChangesToCancelled(int openedReturns)
        {
            var tcs = new TaskCompletionSource();
            var orderMock = new Mock<IOrder>();
            orderMock.SetupGet(o => o.Id).Returns("RACE-CONDITION-ID");

            var statusSetup = orderMock.SetupSequence(o => o.Status);
            for (int i = 0; i < openedReturns; i++)
                statusSetup.Returns(OrderStatus.Opened);
            statusSetup.Returns(OrderStatus.Cancelled);

            _loggerMock
                .Setup(l => l.LogVerbose(It.Is<string>(s => s.Contains("aborted"))))
                .Callback(tcs.SetResult);

            _service.Cancel(orderMock.Object, useLeadingJitter: true);

            await tcs.Task.WaitAsync(TimeSpan.FromSeconds(5));

            _loggerMock.Verify(
                l => l.LogVerbose(It.Is<string>(s => s.Contains("aborted"))),
                Times.Once
            );
            orderMock.Verify(o => o.Cancel(), Times.Never);
        }

        [Fact]
        public async Task Cancel_Aborts_WhenReportedCancelledImmediately()
        {
            var orderMock = new Mock<IOrder>();
            orderMock.SetupGet(o => o.Id).Returns("IDEMPOTENT-ID");
            orderMock.SetupGet(o => o.Status).Returns(OrderStatus.Opened);

            var tcs = new TaskCompletionSource();
            _loggerMock
                .Setup(l => l.LogVerbose(It.Is<string>(s => s.Contains("aborted"))))
                .Callback(tcs.SetResult);

            // Simulate the platform event
            _service.Cancel(orderMock.Object, useLeadingJitter: true);
            _service.ReportCancelledOrder("IDEMPOTENT-ID");

            // We wait for the "aborted" log message
            await tcs.Task.WaitAsync(TimeSpan.FromSeconds(5));

            // Never called, because we reported order as cancelled before the background task had a chance to execute.
            orderMock.Verify(o => o.Cancel(), Times.Never);

            _loggerMock.Verify(
                l => l.LogVerbose(It.Is<string>(s => s.Contains("aborted"))),
                Times.Once
            );
        }

        [Fact]
        public async Task Place_Aborts_WhenCancellationTokenSignaled()
        {
            var cancellationToken = new CancellationToken(canceled: true);
            var requestMock = new Mock<IPlaceOrderRequestParameters>();
            requestMock.SetupGet(r => r.RequestId).Returns(999L);
            requestMock.SetupGet(r => r.CancellationToken).Returns(cancellationToken);

            // Start Place
            _service.Place(requestMock.Object, useLeadingJitter: true);

            await Task.Delay(100, CancellationToken.None); // Wait for the background task to start

            requestMock.Verify(r => r.Send(), Times.Never);
            _loggerMock.Verify(
                l => l.LogVerbose(It.Is<string>(s => s.Contains("aborted"))),
                Times.Once
            );
        }

        [Theory]
        [InlineData(5.0, Side.Buy, 5.0)]
        [InlineData(10.0, Side.Sell, -10.0)]
        [InlineData(0.0, Side.Buy, 0.0)]
        [InlineData(0.0, Side.Sell, 0.0)]
        public void GetNetPositionQuantity_ReturnsCorrectNetPosition(double quantity, Side side, double expectedNetPos)
        {
            var accMock = new Mock<IAccount>();
            accMock.SetupGet(a => a.Id).Returns("acc1");

            var symMock = new Mock<ISymbol>();
            symMock.SetupGet(s => s.Id).Returns("sym1");

            var posMock = new Mock<IPosition>();
            posMock.SetupGet(p => p.Account).Returns(accMock.Object);
            posMock.SetupGet(p => p.Symbol).Returns(symMock.Object);
            posMock.SetupGet(p => p.Side).Returns(side);
            posMock.SetupGet(p => p.Quantity).Returns(quantity);

            // Local instance with our mocked position
            var localService = new TradingService(
                _loggerMock.Object,
                () => [posMock.Object],
                () => [],
                (_, _) => [],
                new TradingServiceSettings()
            );

            var netPos = localService.GetNetPositionQuantity(accMock.Object, symMock.Object);

            Assert.Equal(expectedNetPos, netPos);
        }

        [Fact]
        public void GetNetPositionQuantity_NoPosition_ReturnsZero()
        {
            var accMock = new Mock<IAccount>();
            accMock.SetupGet(a => a.Id).Returns("acc1");

            var symMock = new Mock<ISymbol>();
            symMock.SetupGet(s => s.Id).Returns("sym1");

            // Local instance with an EMPTY position list
            var localService = new TradingService(
                _loggerMock.Object,
                () => [],
                () => [],
                (_, _) => [],
                new TradingServiceSettings()
            );

            var netPos = localService.GetNetPositionQuantity(accMock.Object, symMock.Object);

            Assert.Equal(0.0, netPos);
        }

        #region GetLastTradedSize

        [Fact]
        public void GetLastTradedSize_NoFillsFlat_ReturnsZero()
        {
            var (acc, sym) = MakeAccSym();
            var svc = MakeServiceWithFills(positions: [], fills: []);

            Assert.Equal(0, svc.GetLastTradedSize(acc, sym));
        }

        [Fact]
        public void GetLastTradedSize_NoFillsHoldingThree_ReturnsThree()
        {
            var (acc, sym) = MakeAccSym();
            var pos = MakePosition(acc, sym, Side.Buy, 3);
            var svc = MakeServiceWithFills(positions: [pos], fills: []);

            Assert.Equal(3, svc.GetLastTradedSize(acc, sym));
        }

        [Fact]
        public void GetLastTradedSize_RoundTripFlat_ReturnsThree()
        {
            // Buy 3 then sell 3 -> currently flat. Walk-back should find a 3-lot cycle.
            var (acc, sym) = MakeAccSym();
            var t0 = DateTime.UtcNow.AddMinutes(-10);
            var fills = new[]
            {
                MakeTrade(acc, sym, Side.Buy, 3, t0),
                MakeTrade(acc, sym, Side.Sell, 3, t0.AddMinutes(2)),
            };
            var svc = MakeServiceWithFills(positions: [], fills: fills);

            Assert.Equal(3, svc.GetLastTradedSize(acc, sym));
        }

        [Fact]
        public void GetLastTradedSize_ScaleOutFromThreeToTwo_ReturnsThree()
        {
            // Bought 3, sold 1, holding 2. Walk-back: net=2, undo sell 1 -> 3 (max), undo buy 3 -> 0.
            var (acc, sym) = MakeAccSym();
            var t0 = DateTime.UtcNow.AddMinutes(-10);
            var fills = new[]
            {
                MakeTrade(acc, sym, Side.Buy, 3, t0),
                MakeTrade(acc, sym, Side.Sell, 1, t0.AddMinutes(2)),
            };
            var pos = MakePosition(acc, sym, Side.Buy, 2);
            var svc = MakeServiceWithFills(positions: [pos], fills: fills);

            Assert.Equal(3, svc.GetLastTradedSize(acc, sym));
        }

        [Fact]
        public void GetLastTradedSize_AddOnFromTwoToThree_ReturnsThree()
        {
            // Bought 2, bought 1 more, holding 3. Walk-back: net=3, undo buy 1 -> 2, undo buy 2 -> 0.
            var (acc, sym) = MakeAccSym();
            var t0 = DateTime.UtcNow.AddMinutes(-10);
            var fills = new[]
            {
                MakeTrade(acc, sym, Side.Buy, 2, t0),
                MakeTrade(acc, sym, Side.Buy, 1, t0.AddMinutes(2)),
            };
            var pos = MakePosition(acc, sym, Side.Buy, 3);
            var svc = MakeServiceWithFills(positions: [pos], fills: fills);

            Assert.Equal(3, svc.GetLastTradedSize(acc, sym));
        }

        [Fact]
        public void GetLastTradedSize_TwoCompletedCyclesFlat_ReturnsMostRecent()
        {
            // Cycle 1: buy 5 / sell 5. Cycle 2: buy 2 / sell 2. Currently flat.
            // Walk-back stops at the boundary of cycle 2 -> max=2, ignores cycle 1.
            var (acc, sym) = MakeAccSym();
            var t0 = DateTime.UtcNow.AddHours(-2);
            var fills = new[]
            {
                MakeTrade(acc, sym, Side.Buy, 5, t0),
                MakeTrade(acc, sym, Side.Sell, 5, t0.AddMinutes(5)),
                MakeTrade(acc, sym, Side.Buy, 2, t0.AddHours(1)),
                MakeTrade(acc, sym, Side.Sell, 2, t0.AddHours(1).AddMinutes(5)),
            };
            var svc = MakeServiceWithFills(positions: [], fills: fills);

            Assert.Equal(2, svc.GetLastTradedSize(acc, sym));
        }

        [Fact]
        public void GetLastTradedSize_ShortPositionPartiallyCovered_ReturnsThree()
        {
            // Sold 3, bought back 1, holding -2. Walk-back: net=-2, undo buy 1 -> -3 (max), undo sell 3 -> 0.
            var (acc, sym) = MakeAccSym();
            var t0 = DateTime.UtcNow.AddMinutes(-10);
            var fills = new[]
            {
                MakeTrade(acc, sym, Side.Sell, 3, t0),
                MakeTrade(acc, sym, Side.Buy, 1, t0.AddMinutes(2)),
            };
            var pos = MakePosition(acc, sym, Side.Sell, 2);
            var svc = MakeServiceWithFills(positions: [pos], fills: fills);

            Assert.Equal(3, svc.GetLastTradedSize(acc, sym));
        }

        [Fact]
        public void GetLastTradedSize_DifferentSymbolFillsIgnored()
        {
            // Fills on sym2 must not influence sym1's last traded size.
            var (acc, sym1) = MakeAccSym(symId: "ESH26");
            var sym2 = MakeSymbol("ESM26");
            var t0 = DateTime.UtcNow.AddMinutes(-10);
            var fills = new[]
            {
                MakeTrade(acc, sym2, Side.Buy, 7, t0),
                MakeTrade(acc, sym2, Side.Sell, 7, t0.AddMinutes(2)),
                MakeTrade(acc, sym1, Side.Buy, 2, t0.AddMinutes(3)),
                MakeTrade(acc, sym1, Side.Sell, 2, t0.AddMinutes(4)),
            };
            var svc = MakeServiceWithFills(positions: [], fills: fills);

            Assert.Equal(2, svc.GetLastTradedSize(acc, sym1));
        }

        [Fact]
        public void GetLastTradedSize_DifferentAccountFillsIgnored()
        {
            var sym = MakeSymbol("MNQ");
            var acc1 = MakeAccount("acc-target");
            var acc2 = MakeAccount("acc-other");
            var t0 = DateTime.UtcNow.AddMinutes(-10);
            var fills = new[]
            {
                MakeTrade(acc2, sym, Side.Buy, 10, t0),
                MakeTrade(acc2, sym, Side.Sell, 10, t0.AddMinutes(2)),
                MakeTrade(acc1, sym, Side.Buy, 1, t0.AddMinutes(3)),
                MakeTrade(acc1, sym, Side.Sell, 1, t0.AddMinutes(4)),
            };
            var svc = MakeServiceWithFills(positions: [], fills: fills);

            Assert.Equal(1, svc.GetLastTradedSize(acc1, sym));
        }

        #endregion

        #region Test helpers for GetLastTradedSize

        private TradingService MakeServiceWithFills(IPosition[] positions, ITrade[] fills) =>
            new(
                _loggerMock.Object,
                () => positions,
                () => [],
                (_, _) => fills,
                new TradingServiceSettings()
            );

        private static (IAccount acc, ISymbol sym) MakeAccSym(
            string accId = "acc1",
            string symId = "sym1") =>
            (MakeAccount(accId), MakeSymbol(symId));

        private static IAccount MakeAccount(string id)
        {
            var m = new Mock<IAccount>();
            m.SetupGet(a => a.Id).Returns(id);
            return m.Object;
        }

        private static ISymbol MakeSymbol(string id)
        {
            var m = new Mock<ISymbol>();
            m.SetupGet(s => s.Id).Returns(id);
            return m.Object;
        }

        private static IPosition MakePosition(IAccount acc, ISymbol sym, Side side, double qty)
        {
            var m = new Mock<IPosition>();
            m.SetupGet(p => p.Account).Returns(acc);
            m.SetupGet(p => p.Symbol).Returns(sym);
            m.SetupGet(p => p.Side).Returns(side);
            m.SetupGet(p => p.Quantity).Returns(qty);
            return m.Object;
        }

        private static ITrade MakeTrade(IAccount acc, ISymbol sym, Side side, double qty, DateTime when)
        {
            var m = new Mock<ITrade>();
            m.SetupGet(t => t.Account).Returns(acc);
            m.SetupGet(t => t.Symbol).Returns(sym);
            m.SetupGet(t => t.Side).Returns(side);
            m.SetupGet(t => t.Quantity).Returns(qty);
            m.SetupGet(t => t.DateTime).Returns(when);
            return m.Object;
        }

        #endregion

        public void Dispose() => _service.Dispose();
    }
}
