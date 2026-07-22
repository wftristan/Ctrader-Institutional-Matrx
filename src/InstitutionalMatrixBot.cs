using System;
using System.Linq;
using cAlgo.API;
using cAlgo.API.Internals;
using cAlgo.API.Indicators;

namespace cAlgo.Robots
{
    [Robot(TimeZone = TimeZones.UTC, AccessRights = AccessRights.None)]
    public class InstitutionalMatrixBot : Robot
    {
        // 1. Upgraded Risk Configuration Matrix
        [Parameter("Base Account Risk (%)", Group = "Risk Management", DefaultValue = 0.25, MinValue = 0.05, MaxValue = 2.0)]
        public double RiskPercent { get; set; }

        [Parameter("Commodity Scaled Risk (%)", Group = "Risk Management", DefaultValue = 0.10, MinValue = 0.01, MaxValue = 1.0)]
        public double CommodityRiskPercent { get; set; }

        [Parameter("Risk-to-Reward Ratio (1:X)", Group = "Risk Management", DefaultValue = 3.0, MinValue = 1.0)]
        public double RiskRewardRatio { get; set; }

        [Parameter("Stop Loss Buffer (Pips)", Group = "Execution Filters", DefaultValue = 2.0, MinValue = 0.0)]
        public double SlBufferPips { get; set; }

        // 2. Advanced Odds Enhancers Configuration
        [Parameter("Filter Time of Day", Group = "Odds Enhancer: Time of Day", DefaultValue = true)]
        public bool UseTimeFilter { get; set; }

        [Parameter("Start Trading Hour (Server)", Group = "Odds Enhancer: Time of Day", DefaultValue = 8, MinValue = 0, MaxValue = 23)]
        public int StartHour { get; set; }

        [Parameter("End Trading Hour (Server)", Group = "Odds Enhancer: Time of Day", DefaultValue = 22, MinValue = 0, MaxValue = 23)]
        public int EndHour { get; set; }

        [Parameter("Filter Macro Curve", Group = "Odds Enhancer: Curve Location", DefaultValue = true)]
        public bool UseCurveFilter { get; set; }

        [Parameter("Filter Zone Achievement", Group = "Odds Enhancer: Structure Break", DefaultValue = true)]
        public bool UseAchievementFilter { get; set; }

        private Bars _dailyBars;
        private bool _firstTickLogged;

        private bool IsCommodity => SymbolName.Contains("XBR") || SymbolName.Contains("BRENT") || SymbolName.Contains("XAU") || SymbolName.Contains("GOLD");

        protected override void OnStart()
        {
            _dailyBars = MarketData.GetBars(TimeFrame.Daily);
            Print($"Advanced Multi-Filter Matrix Engine V2.2 Online. Symbol={SymbolName} ChartTimeFrame={Chart.TimeFrame} BarsCount={Bars.Count} LastBarOpen={(Bars.Count > 0 ? Bars.OpenTimes[Bars.Count - 1].ToString("yyyy-MM-dd HH:mm") : "n/a")}");

            // Independent diagnostic: confirms whether bar-close events are reaching the
            // robot at all, separate from whether the OnBar() override itself is firing.
            Bars.BarOpened += bars => Print($"[BAROPENED-EVENT] {SymbolName} Bars.BarOpened fired at {Server.TimeInUtc:yyyy-MM-dd HH:mm:ss}");
        }

        protected override void OnBar()
        {
            Print($"[HEARTBEAT] {SymbolName} OnBar fired at {Server.TimeInUtc:yyyy-MM-dd HH:mm} barCount={Bars.Count} lastClosedOpen={(Bars.Count >= 2 ? Bars.OpenTimes[Bars.Count - 2].ToString("yyyy-MM-dd HH:mm") : "n/a")}");

            if (IsWeekendHalt(Server.TimeInUtc))
            {
                Print($"[REJECT] {SymbolName} weekend halt");
                return;
            }
            if (Bars.Count < 25)
            {
                Print($"[REJECT] {SymbolName} insufficient bars ({Bars.Count} < 25)");
                return;
            }
            int moveOutIndex = Bars.Count - 2;

            if (UseTimeFilter)
            {
                // StartHour/EndHour apply uniformly to every symbol so trading-window
                // behavior is identical and comparable across all instances.
                int candleHour = Bars.OpenTimes[moveOutIndex].Hour;
                if (candleHour < StartHour || candleHour >= EndHour)
                {
                    Print($"[REJECT] {SymbolName} time filter - candleHour={candleHour} window=[{StartHour},{EndHour})");
                    return;
                }
            }

            if (IsBaseCandle(moveOutIndex))
            {
                Print($"[REJECT] {SymbolName} move-out candle is itself a base candle");
                return;
            }
            int baseCount = 0;
            int checkIndex = moveOutIndex - 1;
            while (checkIndex >= 0 && IsBaseCandle(checkIndex))
            {
                baseCount++;
                checkIndex--;
                if (baseCount > 5) break;
            }

            if (baseCount < 1 || baseCount > 5)
            {
                Print($"[REJECT] {SymbolName} baseCount={baseCount} outside 1-5 range");
                return;
            }
            int firstBaseIndex = moveOutIndex - baseCount;
            int lastBaseIndex = moveOutIndex - 1;

            bool isBullishMoveOut = Bars.ClosePrices[moveOutIndex] > Bars.OpenPrices[moveOutIndex];
            Print($"[CANDIDATE] {SymbolName} {(isBullishMoveOut ? "Demand" : "Supply")} moveOutTime={Bars.OpenTimes[moveOutIndex]:yyyy-MM-dd HH:mm} baseCount={baseCount}");
            if (isBullishMoveOut)
            {
                ProcessDemandZone(firstBaseIndex, lastBaseIndex, moveOutIndex, baseCount);
            }
            else
            {
                ProcessSupplyZone(firstBaseIndex, lastBaseIndex, moveOutIndex, baseCount);
            }
        }

        protected override void OnTick()
        {
            if (!_firstTickLogged)
            {
                _firstTickLogged = true;
                Print($"[TICK-HEARTBEAT] {SymbolName} first tick received at {Server.TimeInUtc:yyyy-MM-dd HH:mm:ss}, Bid={Symbol.Bid}");
            }

            if (Server.TimeInUtc.DayOfWeek == DayOfWeek.Friday && Server.TimeInUtc.Hour >= 20)
            {
                LiquidateEntireProgram();
                return;
            }

            if (IsWeekendHalt(Server.TimeInUtc)) return;
            ExecuteBreakEvenEngine();
        }

        private bool IsWeekendHalt(DateTime time)
        {
            if (time.DayOfWeek == DayOfWeek.Saturday || time.DayOfWeek == DayOfWeek.Sunday) return true;
            if (time.DayOfWeek == DayOfWeek.Friday && time.Hour >= 20) return true;
            if (time.DayOfWeek == DayOfWeek.Monday && time.Hour < 5) return true;
            return false;
        }

        private void LiquidateEntireProgram()
        {
            var labels = new[] { "DemandEntry", "SupplyEntry" };

            foreach (var order in PendingOrders.Where(o => o.SymbolName == SymbolName && labels.Contains(o.Label)).ToArray())
            {
                CancelPendingOrder(order);
            }

            foreach (var position in Positions.Where(p => p.SymbolName == SymbolName && labels.Contains(p.Label)).ToArray())
            {
                ClosePosition(position);
            }
        }

        private void ExecuteBreakEvenEngine()
        {
            var activePositions = Positions.Where(p => p.SymbolName == SymbolName && (p.Label == "DemandEntry" || p.Label == "SupplyEntry")).ToArray();

            foreach (var position in activePositions)
            {
                if (position.StopLoss == null) continue;
                if (position.TradeType == TradeType.Buy && position.StopLoss.Value >= position.EntryPrice) continue;
                if (position.TradeType == TradeType.Sell && position.StopLoss.Value <= position.EntryPrice) continue;

                double initialRiskPriceDistance = Math.Abs(position.EntryPrice - position.StopLoss.Value);

                if (position.TradeType == TradeType.Buy && Symbol.Bid >= (position.EntryPrice + initialRiskPriceDistance))
                {
                    ModifyPosition(position, position.EntryPrice, position.TakeProfit, ProtectionType.Absolute);
                    Print("[1R TRAIL] Stop loss moved to break-even.");
                }
                else if (position.TradeType == TradeType.Sell && Symbol.Ask <= (position.EntryPrice - initialRiskPriceDistance))
                {
                    ModifyPosition(position, position.EntryPrice, position.TakeProfit, ProtectionType.Absolute);
                    Print("[1R TRAIL] Stop loss moved to break-even.");
                }
            }
        }

        private void ProcessDemandZone(int firstBase, int lastBase, int moveOut, int baseCount)
        {
            // Don't stack a new demand order/position on top of one already open for this symbol.
            if (Positions.Any(p => p.SymbolName == SymbolName && p.Label == "DemandEntry"))
            {
                Print($"[REJECT] {SymbolName} Demand - position already open");
                return;
            }

            double proximalLine = baseCount == 1 ? Bars.HighPrices[lastBase] : GetMaxBodyTop(firstBase, lastBase);
            double distalLine = GetMinLow(firstBase, lastBase);

            double baseHeight = proximalLine - distalLine;
            if ((Bars.HighPrices[moveOut] - Bars.LowPrices[moveOut]) < (baseHeight * 3.0))
            {
                Print($"[REJECT] {SymbolName} Demand - failed 3x validation ratio (moveOutRange={Bars.HighPrices[moveOut] - Bars.LowPrices[moveOut]:F5}, baseHeight*3={baseHeight * 3.0:F5})");
                return;
            }

            if (UseAchievementFilter)
            {
                double localHighest = double.MinValue;
                int lookbackWindow = IsCommodity ? 20 : 10;

                for (int i = 1; i <= lookbackWindow; i++)
                {
                    int indexToCheck = moveOut - i;
                    if (indexToCheck >= 0 && Bars.HighPrices[indexToCheck] > localHighest)
                        localHighest = Bars.HighPrices[indexToCheck];
                }

                if (Bars.ClosePrices[moveOut] < localHighest)
                {
                    Print($"[REJECT] {SymbolName} Demand - failed achievement filter (close={Bars.ClosePrices[moveOut]:F5}, localHighest={localHighest:F5})");
                    return;
                }
            }

            if (UseCurveFilter && _dailyBars.Count > 21)
            {
                double dailyHigh20 = double.MinValue;
                double dailyLow20 = double.MaxValue;
                int lastDailyClosedIndex = _dailyBars.Count - 2;
                for (int i = 0; i < 20; i++)
                {
                    int idx = lastDailyClosedIndex - i;
                    if (idx >= 0)
                    {
                        if (_dailyBars.HighPrices[idx] > dailyHigh20) dailyHigh20 = _dailyBars.HighPrices[idx];
                        if (_dailyBars.LowPrices[idx] < dailyLow20) dailyLow20 = _dailyBars.LowPrices[idx];
                    }
                }

                double curveMidpoint = dailyLow20 + ((dailyHigh20 - dailyLow20) * 0.50);
                if (Bars.ClosePrices[moveOut] > curveMidpoint)
                {
                    Print($"[REJECT] {SymbolName} Demand - failed curve filter (close={Bars.ClosePrices[moveOut]:F5}, midpoint={curveMidpoint:F5})");
                    return;
                }
            }

            double entryPrice = proximalLine;
            double stopLossPrice = distalLine - (SlBufferPips * Symbol.PipSize);
            double totalRiskPips = (entryPrice - stopLossPrice) / Symbol.PipSize;
            double takeProfitPrice = entryPrice + (totalRiskPips * RiskRewardRatio * Symbol.PipSize);

            double underlyingRisk = IsCommodity ? CommodityRiskPercent : RiskPercent;
            double cashRisk = Account.Equity * (underlyingRisk / 100.0);

            double volumeUnits = Symbol.NormalizeVolumeInUnits(cashRisk / (totalRiskPips * Symbol.PipValue));

            if (volumeUnits > Symbol.VolumeInUnitsMax || volumeUnits < Symbol.VolumeInUnitsMin)
            {
                Print($"[REJECT] {SymbolName} Demand - volume {volumeUnits} out of range [{Symbol.VolumeInUnitsMin}, {Symbol.VolumeInUnitsMax}]");
                return;
            }

            Print($"[ORDER PLACED] {SymbolName} Demand entry={entryPrice:F5} SL={stopLossPrice:F5} TP={takeProfitPrice:F5} volume={volumeUnits}");
            string zoneId = "Demand_Block_" + firstBase;
            var box = Chart.DrawRectangle(zoneId, firstBase, proximalLine, Bars.Count + 24, distalLine, Color.Green);
            box.IsFilled = true;

            CancelPendingOrders("DemandEntry");
            PlaceLimitOrder(TradeType.Buy, SymbolName, volumeUnits, entryPrice, "DemandEntry", stopLossPrice, takeProfitPrice, ProtectionType.Absolute);
        }

        private void ProcessSupplyZone(int firstBase, int lastBase, int moveOut, int baseCount)
        {
            // Don't stack a new supply order/position on top of one already open for this symbol.
            if (Positions.Any(p => p.SymbolName == SymbolName && p.Label == "SupplyEntry"))
            {
                Print($"[REJECT] {SymbolName} Supply - position already open");
                return;
            }

            double proximalLine = baseCount == 1 ? Bars.LowPrices[lastBase] : GetMinBodyBottom(firstBase, lastBase);
            double distalLine = GetMaxHigh(firstBase, lastBase);

            double baseHeight = distalLine - proximalLine;
            if ((Bars.HighPrices[moveOut] - Bars.LowPrices[moveOut]) < (baseHeight * 3.0))
            {
                Print($"[REJECT] {SymbolName} Supply - failed 3x validation ratio (moveOutRange={Bars.HighPrices[moveOut] - Bars.LowPrices[moveOut]:F5}, baseHeight*3={baseHeight * 3.0:F5})");
                return;
            }

            if (UseAchievementFilter)
            {
                double localLowest = double.MaxValue;
                int lookbackWindow = IsCommodity ? 20 : 10;

                for (int i = 1; i <= lookbackWindow; i++)
                {
                    int indexToCheck = moveOut - i;
                    if (indexToCheck >= 0 && Bars.LowPrices[indexToCheck] < localLowest)
                        localLowest = Bars.LowPrices[indexToCheck];
                }

                if (Bars.ClosePrices[moveOut] > localLowest)
                {
                    Print($"[REJECT] {SymbolName} Supply - failed achievement filter (close={Bars.ClosePrices[moveOut]:F5}, localLowest={localLowest:F5})");
                    return;
                }
            }

            if (UseCurveFilter && _dailyBars.Count > 21)
            {
                double dailyHigh20 = double.MinValue;
                double dailyLow20 = double.MaxValue;
                int lastDailyClosedIndex = _dailyBars.Count - 2;
                for (int i = 0; i < 20; i++)
                {
                    int idx = lastDailyClosedIndex - i;
                    if (idx >= 0)
                    {
                        if (_dailyBars.HighPrices[idx] > dailyHigh20) dailyHigh20 = _dailyBars.HighPrices[idx];
                        if (_dailyBars.LowPrices[idx] < dailyLow20) dailyLow20 = _dailyBars.LowPrices[idx];
                    }
                }

                double curveMidpoint = dailyLow20 + ((dailyHigh20 - dailyLow20) * 0.50);
                if (Bars.ClosePrices[moveOut] < curveMidpoint)
                {
                    Print($"[REJECT] {SymbolName} Supply - failed curve filter (close={Bars.ClosePrices[moveOut]:F5}, midpoint={curveMidpoint:F5})");
                    return;
                }
            }

            double entryPrice = proximalLine;
            double stopLossPrice = distalLine + (SlBufferPips * Symbol.PipSize);
            double totalRiskPips = (stopLossPrice - entryPrice) / Symbol.PipSize;
            double takeProfitPrice = entryPrice - (totalRiskPips * RiskRewardRatio * Symbol.PipSize);

            double underlyingRisk = IsCommodity ? CommodityRiskPercent : RiskPercent;
            double cashRisk = Account.Equity * (underlyingRisk / 100.0);

            double volumeUnits = Symbol.NormalizeVolumeInUnits(cashRisk / (totalRiskPips * Symbol.PipValue));

            if (volumeUnits > Symbol.VolumeInUnitsMax || volumeUnits < Symbol.VolumeInUnitsMin)
            {
                Print($"[REJECT] {SymbolName} Supply - volume {volumeUnits} out of range [{Symbol.VolumeInUnitsMin}, {Symbol.VolumeInUnitsMax}]");
                return;
            }

            Print($"[ORDER PLACED] {SymbolName} Supply entry={entryPrice:F5} SL={stopLossPrice:F5} TP={takeProfitPrice:F5} volume={volumeUnits}");
            string zoneId = "Supply_Block_" + firstBase;
            var box = Chart.DrawRectangle(zoneId, firstBase, proximalLine, Bars.Count + 24, distalLine, Color.Red);
            box.IsFilled = true;

            CancelPendingOrders("SupplyEntry");
            PlaceLimitOrder(TradeType.Sell, SymbolName, volumeUnits, entryPrice, "SupplyEntry", stopLossPrice, takeProfitPrice, ProtectionType.Absolute);
        }

        private bool IsBaseCandle(int index)
        {
            double bodyHeight = Math.Abs(Bars.ClosePrices[index] - Bars.OpenPrices[index]);
            double totalRange = Bars.HighPrices[index] - Bars.LowPrices[index];
            return totalRange > 0 && (bodyHeight / totalRange) <= 0.50;
        }

        private double GetMaxBodyTop(int start, int end)
        {
            double max = 0;
            for (int i = start; i <= end; i++) { double top = Math.Max(Bars.OpenPrices[i], Bars.ClosePrices[i]); if (top > max) max = top; }
            return max;
        }

        private double GetMinBodyBottom(int start, int end)
        {
            double min = double.MaxValue;
            for (int i = start; i <= end; i++) { double bottom = Math.Min(Bars.OpenPrices[i], Bars.ClosePrices[i]); if (bottom < min) min = bottom; }
            return min;
        }

        private double GetMinLow(int start, int end)
        {
            double min = double.MaxValue;
            for (int i = start; i <= end; i++) if (Bars.LowPrices[i] < min) min = Bars.LowPrices[i];
            return min;
        }

        private double GetMaxHigh(int start, int end)
        {
            double max = 0;
            for (int i = start; i <= end; i++) if (Bars.HighPrices[i] > max) max = Bars.HighPrices[i];
            return max;
        }

        private void CancelPendingOrders(string label)
        {
            foreach (var order in PendingOrders.Where(o => o.Label == label && o.SymbolName == SymbolName).ToArray())
            {
                CancelPendingOrder(order);
            }
        }
    }
}
