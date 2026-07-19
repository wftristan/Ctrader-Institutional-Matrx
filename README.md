# Ctrader Institutional Matrix

A cTrader cAlgo cBot implementing a supply/demand zone price-action strategy, with configurable risk sizing, time-of-day filtering, and daily macro curve filtering.

## Usage

cTrader's Automate editor has no native git integration, so the workflow is:

1. Edit `src/InstitutionalMatrixBot.cs` in this repo.
2. Copy its contents into a new/existing cBot in the cTrader Automate editor (or use cTrader's cBot import if available on your plan).
3. Build and backtest/run in cTrader.

## Structure

- `src/InstitutionalMatrixBot.cs` — the cBot source.

## Strategy summary

- Detects a strong "move-out" candle following 1-5 consolidation ("base") candles.
- Builds a demand zone (bullish move-out) or supply zone (bearish move-out) from the base candles' bodies/wicks.
- Places a limit order back into the zone, sized from account equity and configured risk %.
- Optional filters: time-of-day session windows, breakout-vs-recent-highs/lows ("zone achievement"), and daily 20-period range midpoint ("macro curve").
- Moves stop loss to break-even once price reaches 1R in favor of the position.
- Halts trading and flattens positions ahead of the weekend.
