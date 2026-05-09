namespace AutoSizeStrategy.Test
{
    public class HysteresisTests
    {
        // Cap value used when a test wants hysteresis to apply at any plausible size.
        // The Settings UI minimum is 1; this is just a comfortable upper bound for the
        // contract counts these tests work with.
        private const int NoCap = 100;

        // 8% risk budget against $100 cost per contract gives idealSize=8.
        // With effectiveHysteresis=0.08, the buffered raw is 800 / 1.08 / 100 = 7.407 -> 7.

        [Fact]
        public void EffectiveHysteresisZero_BehavesLikeNaiveSizing()
        {
            var withFlag = RiskCalculator.CalculatePositionSize(500, 100, 0, 0, 0);
            var noFlag = RiskCalculator.CalculatePositionSize(500, 100);

            Assert.Equal(5, withFlag.Size);
            Assert.Equal(5, withFlag.IdealSize);
            Assert.Equal(withFlag, noFlag);
        }

        [Fact]
        public void LastTradedSizeZero_AppliesBufferConservatively()
        {
            // positionRisk just clears 5 contracts (500 / 100 = 5).
            // With 8% buffer, bufferedRaw = 500 / 1.08 / 100 = 4.629 -> 4.
            // lastTradedSize=0 means Math.Max(4, 0) = 4 (buffer applies, not skipped).
            var result = RiskCalculator.CalculatePositionSize(500, 100, 0.08, NoCap, 0);

            Assert.Equal(4, result.Size);
            Assert.Equal(5, result.IdealSize);
        }

        [Fact]
        public void SizeUp_DelayedWhenBufferedSizeEqualsLastTradedSize()
        {
            // idealSize = 3 (300/100), bufferedSize = floor(300/1.08/100) = 2.
            // lastTradedSize=2, Math.Max(2, 2) = 2 -> stays at 2.
            var result = RiskCalculator.CalculatePositionSize(300, 100, 0.08, NoCap, 2);

            Assert.Equal(2, result.Size);
            Assert.Equal(3, result.IdealSize);
        }

        [Fact]
        public void SizeUp_TriggersWhenBufferedSizeClearsThreshold()
        {
            // idealSize = floor(500/100) = 5, bufferedSize = floor(500/1.08/100) = 4.
            // lastTradedSize=3 -> Math.Max(4, 3) = 4. Size up by 1 (from 3 to 4).
            var result = RiskCalculator.CalculatePositionSize(500, 100, 0.08, NoCap, 3);

            Assert.Equal(4, result.Size);
            Assert.Equal(5, result.IdealSize);
        }

        [Fact]
        public void SizeDown_Immediate_NotBuffered()
        {
            // idealSize=2, lastTradedSize=3. idealSize < lastTradedSize -> applyHysteresis=false.
            // Returns idealSize=2.
            var result = RiskCalculator.CalculatePositionSize(200, 100, 0.08, 0, 3);

            Assert.Equal(2, result.Size);
            Assert.Equal(2, result.IdealSize);
        }

        [Fact]
        public void OneLossSurvival_AtBoundaryThreshold_HoldsAtNewSize()
        {
            // Setup: cost per contract = 100, risk percent = 8% of available equity.
            // We want positionRisk that *just* clears 3 contracts after the buffer.
            //   bufferedRaw = positionRisk / 1.08 / 100 >= 3
            //   positionRisk >= 324
            // At positionRisk = 324, lastTradedSize=2 -> bufferedSize=3, Size=3, IdealSize=3.
            const double cost = 100;
            const double effectiveHysteresis = 0.08;

            // Equity that produces positionRisk=324 at 8% risk: 324 / 0.08 = 4050.
            double equity = 4050;
            double positionRisk = equity * 0.08;

            var step1 = RiskCalculator.CalculatePositionSize(
                positionRisk, cost, effectiveHysteresis, NoCap, 2);
            Assert.Equal(3, step1.Size);

            // 1R loss at 3 contracts = 3 * cost = 300. Equity falls to 3750.
            // positionRisk = 300, idealSize = 3. lastTradedSize=3 -> applyHysteresis=false.
            // Returns idealSize=3. Survival proven.
            equity -= 300;
            positionRisk = equity * 0.08;

            var step2 = RiskCalculator.CalculatePositionSize(
                positionRisk, cost, effectiveHysteresis, NoCap, 3);
            Assert.Equal(3, step2.Size);

            // 2nd loss: equity 3450, positionRisk=276, idealSize=2 < lastTradedSize=3 -> drops.
            equity -= 300;
            positionRisk = equity * 0.08;

            var step3 = RiskCalculator.CalculatePositionSize(
                positionRisk, cost, effectiveHysteresis, NoCap, 3);
            Assert.Equal(2, step3.Size);
        }

        [Fact]
        public void LargerEffectiveHysteresis_ProducesLargerBuffer()
        {
            // Same positionRisk and cost. lastTradedSize=2.
            // 0.08 buffer: bufferedRaw=500/1.08/100=4.629 -> 4
            // 0.30 buffer: bufferedRaw=500/1.30/100=3.846 -> 3
            var small = RiskCalculator.CalculatePositionSize(500, 100, 0.08, NoCap, 2);
            var large = RiskCalculator.CalculatePositionSize(500, 100, 0.30, NoCap, 2);

            Assert.Equal(4, small.Size);
            Assert.Equal(3, large.Size);
            Assert.True(large.Size < small.Size);
        }

        [Fact]
        public void BufferedSizeBelowLastTradedSize_FloorsAtLastTradedSize()
        {
            // idealSize = floor(450/100) = 4 (just above lastTradedSize=3 so hysteresis applies).
            // bufferedSize = floor(450/1.50/100) = 3. Math.Max(3, 3) = 3.
            // Confirm: never drops below lastTradedSize when sizing up.
            var result = RiskCalculator.CalculatePositionSize(450, 100, 0.50, NoCap, 3);

            Assert.Equal(3, result.Size);
            Assert.Equal(4, result.IdealSize);
        }

        [Theory]
        [InlineData(3)]   // lastTradedSize=3 < cap=4: hysteresis applies
        [InlineData(4)]   // lastTradedSize=4 == cap=4: still applies (cap is inclusive)
        public void HysteresisMaxContracts_AtOrBelowCap_AppliesBuffer(int lastTradedSize)
        {
            // idealSize = 5 (500/100). bufferedSize = 4. Math.Max(4, lastTradedSize) clamps at lastTradedSize.
            var result = RiskCalculator.CalculatePositionSize(500, 100, 0.08, 4, lastTradedSize);

            Assert.Equal(Math.Max(4, lastTradedSize), result.Size);
            Assert.Equal(5, result.IdealSize);
        }

        [Fact]
        public void HysteresisMaxContracts_AboveCap_BypassesBuffer()
        {
            // lastTradedSize=5 > cap=4 -> bypass, returns idealSize directly.
            var result = RiskCalculator.CalculatePositionSize(600, 100, 0.08, 4, 5);

            Assert.Equal(6, result.Size);
            Assert.Equal(6, result.IdealSize);
        }

        [Fact]
        public void HysteresisMaxContractsZero_BypassesAfterAnyPriorTrade_FailSafe()
        {
            // The Settings UI clamps to a minimum of 1, but defend against a stray 0
            // (e.g. uninitialized settings during startup): with lastTradedSize > cap=0,
            // hysteresis bypasses and the naive sizer wins. Worst case (first-ever trade
            // with lastTradedSize=0) only buffers a single conservative entry.
            var result = RiskCalculator.CalculatePositionSize(500, 100, 0.08, 0, 1);

            Assert.Equal(result.IdealSize, result.Size);
            Assert.Equal(5, result.Size);
        }

        [Fact]
        public void BufferScaling_Monotonic()
        {
            // As effectiveHysteresis increases, Size should monotonically decrease (or stay equal).
            int prev = int.MaxValue;
            foreach (double h in new[] { 0.04, 0.08, 0.16, 0.32, 0.64 })
            {
                var result = RiskCalculator.CalculatePositionSize(1000, 100, h, NoCap, 0);
                Assert.True(result.Size <= prev,
                    $"Size {result.Size} at hysteresis {h} not <= prev {prev}");
                prev = result.Size;
            }
        }

        [Fact]
        public void NegativeOrZeroPositionRisk_ReturnsZeroResult()
        {
            var zero = RiskCalculator.CalculatePositionSize(0, 100, 0.08, 0, 3);
            var negative = RiskCalculator.CalculatePositionSize(-50, 100, 0.08, 0, 3);

            Assert.Equal(new PositionSizeResult(0, 0), zero);
            Assert.Equal(new PositionSizeResult(0, 0), negative);
        }

        [Theory]
        [InlineData(double.NaN)]
        [InlineData(double.PositiveInfinity)]
        [InlineData(double.NegativeInfinity)]
        public void NonFiniteEffectiveHysteresis_ThrowsArgumentException(double bad)
        {
            Assert.ThrowsAny<ArgumentException>(() =>
                RiskCalculator.CalculatePositionSize(500, 100, bad, 0, 0)
            );
        }
    }
}
