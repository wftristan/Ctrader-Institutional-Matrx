using System;
using System.Collections.Generic;
using System.Linq;
using cAlgo.API;
using cAlgo.API.Internals;
using cAlgo.API.Indicators;

namespace cAlgo.Robots
{
    [Robot(TimeZone = TimeZones.UTC, AccessRights = AccessRights.None)]
    public class InstitutionalMatrixBot : Robot
    {
        // 1. Risk Configuration - standardized flat across every instrument while testing,
        // so results are comparable like-for-like rather than scaled per-symbol. US 500 is
        // the one deliberate exception: its real margin cost (~330 per unit on this account,
        // confirmed from live [REJECT]...insufficient margin logs) is too large relative to
        // balance for risk-based sizing to work at all - a tighter stop still computes a
        // multi-unit position that blows the margin budget. It always trades the broker's
        // minimum size instead (see IsUS500 usage below); this parameter no longer applies to it.
        [Parameter("Account Risk (%)", Group = "Risk Management", DefaultValue = 2.0, MinValue = 0.05, MaxValue = 2.0)]
        public double RiskPercent { get; set; }

        [Parameter("Risk-to-Reward Ratio (1:X)", Group = "Risk Management", DefaultValue = 3.0, MinValue = 1.0)]
        public double RiskRewardRatio { get; set; }

        [Parameter("Stop Loss Buffer (Pips)", Group = "Execution Filters", DefaultValue = 2.0, MinValue = 0.0)]
        public double SlBufferPips { get; set; }

        // 2. Time-of-day gate - separate from the Odds Enhancer score below, since it's not
        // one of the 8 scored factors in the original methodology.
        [Parameter("Filter Time of Day", Group = "Odds Enhancer: Time of Day", DefaultValue = true)]
        public bool UseTimeFilter { get; set; }

        [Parameter("Start Trading Hour (Server)", Group = "Odds Enhancer: Time of Day", DefaultValue = 8, MinValue = 0, MaxValue = 23)]
        public int StartHour { get; set; }

        [Parameter("End Trading Hour (Server)", Group = "Odds Enhancer: Time of Day", DefaultValue = 22, MinValue = 0, MaxValue = 23)]
        public int EndHour { get; set; }

        // 3. Odds Enhancer scoring - all 8 factors from the original methodology are always
        // evaluated and contribute points (max 15 total); this single threshold replaces the
        // old per-factor on/off toggles as the only gate on setup quality.
        [Parameter("Minimum Score To Trade (0-15)", Group = "Odds Enhancer: Scoring", DefaultValue = 6, MinValue = 0, MaxValue = 15)]
        public int MinimumScore { get; set; }

        private Bars _dailyBars;
        private Bars _itfBars;
        private ExponentialMovingAverage _itfEma;

        // Per-position trail state, keyed by Position.Id. Needed because once the stop is
        // first moved, position.StopLoss no longer reflects the original 1R risk distance,
        // so the original distance and how far the trail has progressed must be remembered
        // independently of the live StopLoss value.
        private readonly Dictionary<int, double> _originalRiskDistance = new Dictionary<int, double>();
        private readonly Dictionary<int, int> _trailStage = new Dictionary<int, int>();

        private bool IsCommodity => SymbolName.Contains("XBR") || SymbolName.Contains("BRENT") || SymbolName.Contains("XAU") || SymbolName.Contains("GOLD");
        private bool IsUS500 => SymbolName.Contains("US 500") || SymbolName.Contains("US500") || SymbolName.Contains("GSPC") || SymbolName.Contains("S&P");

        protected override void OnStart()
        {
            _dailyBars = MarketData.GetBars(TimeFrame.Daily);

            TimeFrame itfTimeFrame = GetOneTierUp(Bars.TimeFrame);
            _itfBars = MarketData.GetBars(itfTimeFrame);
            _itfEma = Indicators.ExponentialMovingAverage(_itfBars.ClosePrices, 20);

            Print($"Advanced Multi-Filter Matrix Engine V2.3 Online. ITF={itfTimeFrame}");

            // One-off dump of this symbol's real sizing constraints. MinVolumeCashPerPip is the
            // $ risk incurred per pip of stop distance when trading the broker's smallest tradable
            // size - it's the floor no risk% setting can get under, and it's what's needed to work
            // out a normalized risk% per market that neither over-risks nor stalls out on rejects.
            double minVolumeCashPerPip = Symbol.VolumeInUnitsMin * Symbol.PipValue;
            Print($"[SYMBOL INFO] {SymbolName} VolumeInUnitsMin={Symbol.VolumeInUnitsMin} VolumeInUnitsMax={Symbol.VolumeInUnitsMax} VolumeInUnitsStep={Symbol.VolumeInUnitsStep} PipValue={Symbol.PipValue:F6} PipSize={Symbol.PipSize} MinVolumeCashPerPip={minVolumeCashPerPip:F4}");
        }

        // Intermediate Timeframe is one tier above the chart this instance is running on:
        // M15 -> H1, H1 -> H4. Anything else falls back to Daily.
        private TimeFrame GetOneTierUp(TimeFrame tf)
        {
            if (tf == TimeFrame.Minute15) return TimeFrame.Hour;
            if (tf == TimeFrame.Hour) return TimeFrame.Hour4;
            if (tf == TimeFrame.Hour4) return TimeFrame.Daily;
            return TimeFrame.Daily;
        }

        protected override void OnBar()
        {
            if (IsWeekendHalt(Server.TimeInUtc)) return;
            if (Bars.Count < 25) return;
            int moveOutIndex = Bars.Count - 2;

            if (UseTimeFilter)
            {
                // StartHour/EndHour apply uniformly to every symbol so trading-window
                // behavior is identical and comparable across all instances.
                int candleHour = Bars.OpenTimes[moveOutIndex].Hour;
                if (candleHour < StartHour || candleHour >= EndHour) return;
            }

            if (IsBaseCandle(moveOutIndex)) return;
            int baseCount = 0;
            int checkIndex = moveOutIndex - 1;
            while (checkIndex >= 0 && IsBaseCandle(checkIndex))
            {
                baseCount++;
                checkIndex--;
                if (baseCount >= 10) break; // beyond this scores 0 for base-candle-count anyway
            }

            if (baseCount < 1) return; // need at least one base candle for a zone to exist at all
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
            if (Server.TimeInUtc.DayOfWeek == DayOfWeek.Friday && Server.TimeInUtc.Hour >= 20)
            {
                LiquidateEntireProgram();
                return;
            }

            if (IsWeekendHalt(Server.TimeInUtc)) return;
            ExecuteTrailingEngine();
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

        // Two-stage trail: at 1R profit, move the stop to breakeven (as before); at 2R
        // profit, move it again to lock in +1R, rather than leaving it parked at breakeven
        // for the remainder of the trade. The take profit target is never changed - this
        // only protects more of a favorable move that stalls before reaching the full target.
        private void ExecuteTrailingEngine()
        {
            var activePositions = Positions.Where(p => p.SymbolName == SymbolName && (p.Label == "DemandEntry" || p.Label == "SupplyEntry")).ToArray();

            foreach (var position in activePositions)
            {
                if (position.StopLoss == null) continue;

                if (!_originalRiskDistance.ContainsKey(position.Id))
                {
                    _originalRiskDistance[position.Id] = Math.Abs(position.EntryPrice - position.StopLoss.Value);
                    _trailStage[position.Id] = 0;
                }

                double oneR = _originalRiskDistance[position.Id];
                int stage = _trailStage[position.Id];
                if (stage >= 2 || oneR <= 0) continue;

                bool isBuy = position.TradeType == TradeType.Buy;
                double currentPrice = isBuy ? Symbol.Bid : Symbol.Ask;
                double favorableMove = isBuy ? currentPrice - position.EntryPrice : position.EntryPrice - currentPrice;

                if (stage < 1 && favorableMove >= oneR)
                {
                    ModifyPosition(position, position.EntryPrice, position.TakeProfit, ProtectionType.Absolute);
                    _trailStage[position.Id] = 1;
                    Print($"[TRAIL] {SymbolName} stage 1: stop moved to break-even at {favorableMove / oneR:F2}R.");
                }
                else if (stage < 2 && favorableMove >= oneR * 2.0)
                {
                    double lockedInPrice = isBuy ? position.EntryPrice + oneR : position.EntryPrice - oneR;
                    ModifyPosition(position, lockedInPrice, position.TakeProfit, ProtectionType.Absolute);
                    _trailStage[position.Id] = 2;
                    Print($"[TRAIL] {SymbolName} stage 2: stop moved to +1R at {favorableMove / oneR:F2}R.");
                }
            }
        }

        private void ProcessDemandZone(int firstBase, int lastBase, int moveOut, int baseCount)
        {
            double proximalLine = baseCount == 1 ? Bars.HighPrices[lastBase] : GetMaxBodyTop(firstBase, lastBase);
            double distalLine = GetMinLow(firstBase, lastBase);
            double baseHeight = proximalLine - distalLine;
            double moveOutRange = Bars.HighPrices[moveOut] - Bars.LowPrices[moveOut];

            var s = new List<string>();
            int score = 0;

            // 1. Zone Achievement (0 or 2): close must break the recent local high.
            double localHighest = double.MinValue;
            int achievementLookback = IsCommodity ? 20 : 10;
            for (int i = 1; i <= achievementLookback; i++)
            {
                int idx = moveOut - i;
                if (idx >= 0 && Bars.HighPrices[idx] > localHighest) localHighest = Bars.HighPrices[idx];
            }
            int achievementScore = Bars.ClosePrices[moveOut] >= localHighest ? 2 : 0;
            score += achievementScore; s.Add($"Achievement={achievementScore}");

            // 2. Base Candle Count (0/1/2): tighter consolidation scores higher.
            int baseCountScore = baseCount <= 3 ? 2 : (baseCount <= 6 ? 1 : 0);
            score += baseCountScore; s.Add($"BaseCandles={baseCountScore}");

            // 3. Zone Freshness (1 or 2): has price already traded through this range recently?
            bool fresh = IsZoneFresh(proximalLine, distalLine, firstBase, 50);
            int freshnessScore = fresh ? 2 : 1;
            score += freshnessScore; s.Add($"Freshness={freshnessScore}");

            // 4. Risk-to-Reward Ratio (0/1/2), scored from the configured ratio.
            int rrScore = RiskRewardRatio >= 4.0 ? 2 : (RiskRewardRatio >= 2.5 ? 1 : 0);
            score += rrScore; s.Add($"RR={rrScore}");

            // 5. Zone Strength (0/1/2): graduated version of the move-out/base ratio.
            double strengthRatio = baseHeight > 0 ? moveOutRange / baseHeight : 0;
            int strengthScore = strengthRatio >= 3.0 ? 2 : (strengthRatio >= 1.5 ? 1 : 0);
            score += strengthScore; s.Add($"Strength={strengthScore}");

            // 6 & 7. ITF Trend (0/1/2) and EMA20 Confluence (0/1).
            int trendScore = 0, emaScore = 0;
            if (_itfBars.Count > 25 && _itfEma.Result.Count > 25)
            {
                int itfIdx = _itfBars.Count - 2;
                double emaNow = _itfEma.Result[itfIdx];
                double emaPrior = _itfEma.Result[Math.Max(0, itfIdx - 5)];
                bool itfUptrend = _itfBars.ClosePrices[itfIdx] > emaNow && emaNow > emaPrior;
                bool itfDowntrend = _itfBars.ClosePrices[itfIdx] < emaNow && emaNow < emaPrior;

                trendScore = itfUptrend ? 2 : (!itfDowntrend ? 1 : 0);
                score += trendScore; s.Add($"Trend={trendScore}");

                double zoneLow = Math.Min(proximalLine, distalLine);
                double zoneHigh = Math.Max(proximalLine, distalLine);
                bool emaInZone = emaNow >= zoneLow && emaNow <= zoneHigh;
                emaScore = (emaInZone && itfUptrend) ? 1 : 0;
                score += emaScore; s.Add($"EMA={emaScore}");
            }
            else
            {
                s.Add("Trend=0(no data)"); s.Add("EMA=0(no data)");
            }

            // 8. Price Direction + Curve Location (0 or 2): bottom half of the 20-day daily range.
            int curveScore = 0;
            if (_dailyBars.Count > 21)
            {
                double dailyHigh20 = double.MinValue, dailyLow20 = double.MaxValue;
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
                double curveMidpoint = dailyLow20 + (dailyHigh20 - dailyLow20) * 0.50;
                curveScore = Bars.ClosePrices[moveOut] <= curveMidpoint ? 2 : 0;
            }
            score += curveScore; s.Add($"Curve={curveScore}");

            Print($"[SCORE] {SymbolName} Demand total={score}/15 ({string.Join(", ", s)})");

            // Checked after scoring so every candidate gets logged regardless of open positions.
            // Blocks a new Demand entry if a position is already open on this symbol in either
            // direction, or if an opposite-direction (Supply) order is still resting - only one
            // net directional stance is allowed per symbol at a time. A same-direction pending
            // order is still fine to replace (handled by CancelPendingOrders below).
            bool positionOpen = Positions.Any(p => p.SymbolName == SymbolName && (p.Label == "DemandEntry" || p.Label == "SupplyEntry"));
            bool oppositePending = PendingOrders.Any(o => o.SymbolName == SymbolName && o.Label == "SupplyEntry");
            if (positionOpen || oppositePending)
            {
                Print($"[REJECT] {SymbolName} Demand - already exposed on this symbol (open position or opposite pending order)");
                return;
            }

            if (score < MinimumScore)
            {
                Print($"[REJECT] {SymbolName} Demand - score {score} below minimum {MinimumScore}");
                return;
            }

            double entryPrice = proximalLine;
            double stopLossPrice = distalLine - (SlBufferPips * Symbol.PipSize);
            double totalRiskPips = (entryPrice - stopLossPrice) / Symbol.PipSize;
            double takeProfitPrice = entryPrice + (totalRiskPips * RiskRewardRatio * Symbol.PipSize);

            // US 500's real margin cost (~330/unit on this account) is too large relative to
            // balance for risk-based sizing to ever work reliably - a tight stop still computes
            // a multi-unit position that blows the margin budget. It always trades the broker's
            // minimum size instead; every other symbol keeps risk-based sizing as before.
            double volumeUnits;
            if (IsUS500)
            {
                volumeUnits = Symbol.VolumeInUnitsMin;
            }
            else
            {
                // Balance (not Equity) is used so the risked amount is based on closed P&L only,
                // not inflated or deflated by whatever's currently floating on open positions -
                // keeps sizing standardized and comparable while testing.
                double cashRisk = Account.Balance * (RiskPercent / 100.0);

                // Check the RAW risk-calculated volume against the broker's min/max BEFORE
                // normalizing. NormalizeVolumeInUnits rounds a too-small volume UP to the
                // minimum tradable size rather than producing something below it, so checking
                // the normalized value here would silently oversize the trade instead of
                // skipping it as intended.
                double rawVolumeUnits = cashRisk / (totalRiskPips * Symbol.PipValue);
                if (rawVolumeUnits < Symbol.VolumeInUnitsMin || rawVolumeUnits > Symbol.VolumeInUnitsMax)
                {
                    Print($"[REJECT] {SymbolName} Demand - risk-calculated volume {rawVolumeUnits} out of range [{Symbol.VolumeInUnitsMin}, {Symbol.VolumeInUnitsMax}] (RiskPercent={RiskPercent}, balance={Account.Balance:F2}, cashRisk={cashRisk:F4}, stopPips={totalRiskPips:F2})");
                    return;
                }
                volumeUnits = Symbol.NormalizeVolumeInUnits(rawVolumeUnits);
            }

            // Check available margin BEFORE placing. Without this, an order the account can't
            // actually afford still gets sent and briefly accepted by the broker, only to be
            // rejected asynchronously seconds/minutes later once margin is reserved - during
            // which the stacking guard above treats the symbol as exposed for a position that
            // was never really going to exist.
            double requiredMargin = Symbol.GetEstimatedMargin(TradeType.Buy, volumeUnits);
            if (requiredMargin > Account.FreeMargin)
            {
                Print($"[REJECT] {SymbolName} Demand - insufficient margin: requires {requiredMargin:F2}, free margin {Account.FreeMargin:F2} (volume={volumeUnits})");
                return;
            }

            Print($"[ORDER PLACED] {SymbolName} Demand entry={entryPrice:F5} SL={stopLossPrice:F5} TP={takeProfitPrice:F5} volume={volumeUnits} score={score}");
            string zoneId = "Demand_Block_" + firstBase;
            var box = Chart.DrawRectangle(zoneId, firstBase, proximalLine, Bars.Count + 24, distalLine, Color.Green);
            box.IsFilled = true;

            CancelPendingOrders("DemandEntry");
            PlaceLimitOrder(TradeType.Buy, SymbolName, volumeUnits, entryPrice, "DemandEntry", stopLossPrice, takeProfitPrice, ProtectionType.Absolute);
        }

        private void ProcessSupplyZone(int firstBase, int lastBase, int moveOut, int baseCount)
        {
            double proximalLine = baseCount == 1 ? Bars.LowPrices[lastBase] : GetMinBodyBottom(firstBase, lastBase);
            double distalLine = GetMaxHigh(firstBase, lastBase);
            double baseHeight = distalLine - proximalLine;
            double moveOutRange = Bars.HighPrices[moveOut] - Bars.LowPrices[moveOut];

            var s = new List<string>();
            int score = 0;

            // 1. Zone Achievement (0 or 2): close must break the recent local low.
            double localLowest = double.MaxValue;
            int achievementLookback = IsCommodity ? 20 : 10;
            for (int i = 1; i <= achievementLookback; i++)
            {
                int idx = moveOut - i;
                if (idx >= 0 && Bars.LowPrices[idx] < localLowest) localLowest = Bars.LowPrices[idx];
            }
            int achievementScore = Bars.ClosePrices[moveOut] <= localLowest ? 2 : 0;
            score += achievementScore; s.Add($"Achievement={achievementScore}");

            // 2. Base Candle Count (0/1/2): tighter consolidation scores higher.
            int baseCountScore = baseCount <= 3 ? 2 : (baseCount <= 6 ? 1 : 0);
            score += baseCountScore; s.Add($"BaseCandles={baseCountScore}");

            // 3. Zone Freshness (1 or 2): has price already traded through this range recently?
            bool fresh = IsZoneFresh(proximalLine, distalLine, firstBase, 50);
            int freshnessScore = fresh ? 2 : 1;
            score += freshnessScore; s.Add($"Freshness={freshnessScore}");

            // 4. Risk-to-Reward Ratio (0/1/2), scored from the configured ratio.
            int rrScore = RiskRewardRatio >= 4.0 ? 2 : (RiskRewardRatio >= 2.5 ? 1 : 0);
            score += rrScore; s.Add($"RR={rrScore}");

            // 5. Zone Strength (0/1/2): graduated version of the move-out/base ratio.
            double strengthRatio = baseHeight > 0 ? moveOutRange / baseHeight : 0;
            int strengthScore = strengthRatio >= 3.0 ? 2 : (strengthRatio >= 1.5 ? 1 : 0);
            score += strengthScore; s.Add($"Strength={strengthScore}");

            // 6 & 7. ITF Trend (0/1/2) and EMA20 Confluence (0/1).
            int trendScore = 0, emaScore = 0;
            if (_itfBars.Count > 25 && _itfEma.Result.Count > 25)
            {
                int itfIdx = _itfBars.Count - 2;
                double emaNow = _itfEma.Result[itfIdx];
                double emaPrior = _itfEma.Result[Math.Max(0, itfIdx - 5)];
                bool itfUptrend = _itfBars.ClosePrices[itfIdx] > emaNow && emaNow > emaPrior;
                bool itfDowntrend = _itfBars.ClosePrices[itfIdx] < emaNow && emaNow < emaPrior;

                trendScore = itfDowntrend ? 2 : (!itfUptrend ? 1 : 0);
                score += trendScore; s.Add($"Trend={trendScore}");

                double zoneLow = Math.Min(proximalLine, distalLine);
                double zoneHigh = Math.Max(proximalLine, distalLine);
                bool emaInZone = emaNow >= zoneLow && emaNow <= zoneHigh;
                emaScore = (emaInZone && itfDowntrend) ? 1 : 0;
                score += emaScore; s.Add($"EMA={emaScore}");
            }
            else
            {
                s.Add("Trend=0(no data)"); s.Add("EMA=0(no data)");
            }

            // 8. Price Direction + Curve Location (0 or 2): top half of the 20-day daily range.
            int curveScore = 0;
            if (_dailyBars.Count > 21)
            {
                double dailyHigh20 = double.MinValue, dailyLow20 = double.MaxValue;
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
                double curveMidpoint = dailyLow20 + (dailyHigh20 - dailyLow20) * 0.50;
                curveScore = Bars.ClosePrices[moveOut] >= curveMidpoint ? 2 : 0;
            }
            score += curveScore; s.Add($"Curve={curveScore}");

            Print($"[SCORE] {SymbolName} Supply total={score}/15 ({string.Join(", ", s)})");

            // Checked after scoring so every candidate gets logged regardless of open positions.
            // Blocks a new Supply entry if a position is already open on this symbol in either
            // direction, or if an opposite-direction (Demand) order is still resting - only one
            // net directional stance is allowed per symbol at a time. A same-direction pending
            // order is still fine to replace (handled by CancelPendingOrders below).
            bool positionOpen = Positions.Any(p => p.SymbolName == SymbolName && (p.Label == "DemandEntry" || p.Label == "SupplyEntry"));
            bool oppositePending = PendingOrders.Any(o => o.SymbolName == SymbolName && o.Label == "DemandEntry");
            if (positionOpen || oppositePending)
            {
                Print($"[REJECT] {SymbolName} Supply - already exposed on this symbol (open position or opposite pending order)");
                return;
            }

            if (score < MinimumScore)
            {
                Print($"[REJECT] {SymbolName} Supply - score {score} below minimum {MinimumScore}");
                return;
            }

            double entryPrice = proximalLine;
            double stopLossPrice = distalLine + (SlBufferPips * Symbol.PipSize);
            double totalRiskPips = (stopLossPrice - entryPrice) / Symbol.PipSize;
            double takeProfitPrice = entryPrice - (totalRiskPips * RiskRewardRatio * Symbol.PipSize);

            // US 500's real margin cost (~330/unit on this account) is too large relative to
            // balance for risk-based sizing to ever work reliably - a tight stop still computes
            // a multi-unit position that blows the margin budget. It always trades the broker's
            // minimum size instead; every other symbol keeps risk-based sizing as before.
            double volumeUnits;
            if (IsUS500)
            {
                volumeUnits = Symbol.VolumeInUnitsMin;
            }
            else
            {
                // Balance (not Equity) is used so the risked amount is based on closed P&L only,
                // not inflated or deflated by whatever's currently floating on open positions -
                // keeps sizing standardized and comparable while testing.
                double cashRisk = Account.Balance * (RiskPercent / 100.0);

                // Check the RAW risk-calculated volume against the broker's min/max BEFORE
                // normalizing. NormalizeVolumeInUnits rounds a too-small volume UP to the
                // minimum tradable size rather than producing something below it, so checking
                // the normalized value here would silently oversize the trade instead of
                // skipping it as intended.
                double rawVolumeUnits = cashRisk / (totalRiskPips * Symbol.PipValue);
                if (rawVolumeUnits < Symbol.VolumeInUnitsMin || rawVolumeUnits > Symbol.VolumeInUnitsMax)
                {
                    Print($"[REJECT] {SymbolName} Supply - risk-calculated volume {rawVolumeUnits} out of range [{Symbol.VolumeInUnitsMin}, {Symbol.VolumeInUnitsMax}] (RiskPercent={RiskPercent}, balance={Account.Balance:F2}, cashRisk={cashRisk:F4}, stopPips={totalRiskPips:F2})");
                    return;
                }
                volumeUnits = Symbol.NormalizeVolumeInUnits(rawVolumeUnits);
            }

            // Check available margin BEFORE placing. Without this, an order the account can't
            // actually afford still gets sent and briefly accepted by the broker, only to be
            // rejected asynchronously seconds/minutes later once margin is reserved - during
            // which the stacking guard above treats the symbol as exposed for a position that
            // was never really going to exist.
            double requiredMargin = Symbol.GetEstimatedMargin(TradeType.Sell, volumeUnits);
            if (requiredMargin > Account.FreeMargin)
            {
                Print($"[REJECT] {SymbolName} Supply - insufficient margin: requires {requiredMargin:F2}, free margin {Account.FreeMargin:F2} (volume={volumeUnits})");
                return;
            }

            Print($"[ORDER PLACED] {SymbolName} Supply entry={entryPrice:F5} SL={stopLossPrice:F5} TP={takeProfitPrice:F5} volume={volumeUnits} score={score}");
            string zoneId = "Supply_Block_" + firstBase;
            var box = Chart.DrawRectangle(zoneId, firstBase, proximalLine, Bars.Count + 24, distalLine, Color.Red);
            box.IsFilled = true;

            CancelPendingOrders("SupplyEntry");
            PlaceLimitOrder(TradeType.Sell, SymbolName, volumeUnits, entryPrice, "SupplyEntry", stopLossPrice, takeProfitPrice, ProtectionType.Absolute);
        }

        // Scans back through recent bars, before this zone's base candles began, to see if
        // price has already traded through the zone's price range. If so, treat it as tested
        // rather than a fully fresh/untested zone.
        private bool IsZoneFresh(double proximal, double distal, int beforeIndex, int lookback)
        {
            double zoneLow = Math.Min(proximal, distal);
            double zoneHigh = Math.Max(proximal, distal);
            for (int i = 1; i <= lookback; i++)
            {
                int idx = beforeIndex - i;
                if (idx < 0) break;
                if (Bars.LowPrices[idx] <= zoneHigh && Bars.HighPrices[idx] >= zoneLow) return false;
            }
            return true;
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
