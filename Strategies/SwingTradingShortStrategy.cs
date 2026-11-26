using BotCripto.Models;

namespace BotCripto.Strategies;

// Swing trading SHORT su azioni italiane, candele giornaliere chiuse:
//  0) regime di mercato: FTSE MIB sotto la sua EMA50 (si va corti solo con mercato ribassista)
//  1) trend di fondo ribassista: Close < EMA50 e EMA20 < EMA50 con EMA50 in discesa, Close < EMA200
//  2) rimbalzo: nelle ultime candele l'RSI14 è salito sopra RsiPullback e il massimo ha toccato l'EMA20
//     (restando entro PullbackMaxAboveSlow sopra l'EMA50)
//  3) ripartenza al ribasso: candela ribassista che chiude sotto l'EMA20 e sotto il minimo della candela
//     precedente, RSI in calo e non ipervenduto
// Stop loss sopra lo swing high recente (più un buffer ATR); il target lo calcola il RiskManager (R:R configurato).
// MODALITÀ ATTIVA DI DEFAULT (Mode=1, ottimizzata con backtest 8 anni): breakdown del minimo a 20 giorni con candela ribassista,\n// volume >= 2x la media, trend ribassista (EMA20<EMA50, Close<EMA200), stop a 1,2 ATR (max 10%), R:R 1,7, senza filtro FTSE MIB.\n// Mode=0 (rimbalzo EMA20) e Mode=2 (fade ipercomprato) restano disponibili ma in backtest erano in perdita.\n// Tutti i parametri stanno in StrategyOptions (sovrascrivibili in backtest con --set).
public class SwingTradingShortStrategy
{
    // Letti da appsettings.json (TradingSettings.AllowShort / UseMarketRegimeFilter) all'avvio in Program.cs.
    public static bool AllowShorts { get; set; } = true;
    public static bool UseMarketRegimeFilter { get; set; } = true;

    public static int MinCandles => Math.Max(StrategyOptions.SlowEma + 20, StrategyOptions.LongEmaPeriod > 0 ? StrategyOptions.LongEmaPeriod + 5 : 0);

    // Regime di mercato: true se l'indice (FTSE MIB) NON è abbastanza ribassista, false se lo è, null se dati insufficienti.
    public static bool? IsMarketBullish(List<Candle> marketCandles)
    {
        var closes = marketCandles.Select(c => c.Close).ToList();
        var ema = TechnicalIndicators.CalculateEMA(closes, StrategyOptions.MarketRegimeEmaPeriod);
        if (ema.Count == 0)
            return null;
        var close = closes.Last();
        if (close > ema.Last())
            return true;
        if (StrategyOptions.MarketMinBelowPct > 0 && close > ema.Last() * (1 - StrategyOptions.MarketMinBelowPct))
            return true;
        if (StrategyOptions.MarketMaxDrop10 > 0 && closes.Count > 10
            && close / closes[closes.Count - 11] - 1 < -StrategyOptions.MarketMaxDrop10)
            return true; // dopo un crollo il rimbalzo è più probabile: niente nuovi short
        if (StrategyOptions.MarketFastBelowSlow)
        {
            var f = TechnicalIndicators.CalculateEMA(closes, StrategyOptions.FastEma);
            var s = TechnicalIndicators.CalculateEMA(closes, StrategyOptions.SlowEma);
            if (f.Count == 0 || s.Count == 0 || f.Last() >= s.Last())
                return true;
        }
        return false;
    }

    // marketBullish: usato solo se UseMarketRegimeFilter è attivo (short solo con mercato ribassista).
    public AnalysisResult Analyze(string symbol, List<Candle> candles, bool? marketBullish)
    {
        var result = new AnalysisResult
        {
            Symbol = symbol,
            StrategyName = "Swing Trading Short",
            IsSignal = false,
            Signal = "No Signal",
            AnalysisTime = DateTime.UtcNow
        };

        if (!AllowShorts)
        {
            result.Signal = "Rejected - shorts disabled";
            result.Rejection = RejectionReason.TrendNotAligned;
            return result;
        }

        if (candles.Count < MinCandles)
        {
            result.Rejection = RejectionReason.InsufficientData;
            return result;
        }

        // 0) Regime di mercato (controllo economico, prima del calcolo degli indicatori)
        if (UseMarketRegimeFilter && !StrategyOptions.IgnoreRegime && StrategyOptions.Mode != 2 && marketBullish != false)
        {
            result.Signal = "Rejected - Against market regime";
            result.Rejection = RejectionReason.AgainstMarketRegime;
            return result;
        }

        int pullbackLookback = StrategyOptions.PullbackLookback;
        var closes = candles.Select(c => c.Close).ToList();
        var ema20 = TechnicalIndicators.CalculateEMA(closes, StrategyOptions.FastEma);
        var ema50 = TechnicalIndicators.CalculateEMA(closes, StrategyOptions.SlowEma);
        var rsi = TechnicalIndicators.CalculateRSI(closes);
        if (ema20.Count < pullbackLookback + 1 || ema50.Count < Math.Max(pullbackLookback, StrategyOptions.SlopeLookback) + 1 || rsi.Count < pullbackLookback + 2)
        {
            result.Rejection = RejectionReason.InsufficientData;
            return result;
        }

        var last = candles.Last();
        var prev = candles[candles.Count - 2];
        result.CurrentPrice = last.Close;

        // Le serie sono allineate alla fine: back = candele indietro dall'ultima
        decimal E20(int back) => ema20[ema20.Count - 1 - back];
        decimal E50(int back) => ema50[ema50.Count - 1 - back];
        decimal Rsi(int back) => rsi[rsi.Count - 1 - back];

        var e20 = E20(0);
        var e50 = E50(0);
        var rsiNow = Rsi(0);
        result.Indicators["EMA20"] = e20;
        result.Indicators["EMA50"] = e50;
        result.Indicators["RSI"] = rsiNow;

        // Modalità 2: fade dell'ipercomprato (short su eccesso rialzista + candela di inversione), senza vincolo di trend
        if (StrategyOptions.Mode == 2)
        {
            var atrF = CalculateAtr(candles, StrategyOptions.AtrPeriod);
            bool overbought = false;
            for (int back = 0; back < 3 && !overbought; back++)
            {
                var c = candles[candles.Count - 1 - back];
                overbought = Rsi(back) >= StrategyOptions.FadeRsi && c.High >= E20(back) + atrF * StrategyOptions.FadeAtrDist;
            }
            if (!overbought || !(last.Close < last.Open && last.Close < prev.Low && last.Close < e20 + atrF * StrategyOptions.FadeAtrDist) || rsiNow >= Rsi(1))
            {
                result.Rejection = RejectionReason.NoBreakout;
                return result;
            }
            var stopF = candles.Skip(candles.Count - StrategyOptions.SwingLookback).Max(c => c.High) + atrF * StrategyOptions.AtrStopBuffer;
            var stopPctF = (stopF - last.Close) / last.Close;
            if (stopPctF > StrategyOptions.MaxStopPercent || stopPctF < StrategyOptions.MinStopPercent)
            {
                result.Rejection = RejectionReason.StopLossError;
                return result;
            }
            result.IsSignal = true;
            result.Signal = "🔴 SELL (short) - Fade ipercomprato";
            result.Indicators["StopLoss"] = stopF;
            result.Indicators["ATR"] = atrF;
            result.Indicators["SignalStrength"] = Rsi(1);
            return result;
        }

        // 1) Trend di fondo ribassista
        if (!(last.Close < e50 && e20 < e50 && e50 < E50(StrategyOptions.SlopeLookback)))
        {
            result.Rejection = RejectionReason.TrendNotAligned;
            return result;
        }
        if (StrategyOptions.LongEmaPeriod > 0)
        {
            var longEma = TechnicalIndicators.CalculateEMA(closes, StrategyOptions.LongEmaPeriod);
            if (longEma.Count == 0 || last.Close >= longEma.Last())
            {
                result.Rejection = RejectionReason.TrendNotAligned;
                return result;
            }
        }
        if (StrategyOptions.MinSlowSlopePct > 0 && ema50.Count > 10 && (e50 - E50(10)) / e50 > -StrategyOptions.MinSlowSlopePct)
        {
            result.Rejection = RejectionReason.TrendNotAligned;
            return result;
        }

        if (StrategyOptions.MinDollarVolume > 0 && candles.Count >= 20
            && candles.TakeLast(20).Average(c => c.Volume) * last.Close < StrategyOptions.MinDollarVolume)
        {
            result.Rejection = RejectionReason.VolumeInsufficient;
            return result;
        }

        // Modalità 1: breakdown dei minimi (rottura al ribasso con volume), invece del rimbalzo sull'EMA20
        if (StrategyOptions.Mode == 1)
        {
            int n = StrategyOptions.BreakoutLookback;
            var priorLow = candles.Skip(candles.Count - 1 - n).Take(n).Min(c => c.Low);
            var avgVolume = candles.Skip(candles.Count - 21).Take(20).Average(c => c.Volume);
            var atrB = CalculateAtr(candles, StrategyOptions.AtrPeriod);
            if (!(last.Close < priorLow) || !(last.Close < last.Open)
                || avgVolume <= 0 || last.Volume < avgVolume * StrategyOptions.BreakoutVolRatio
                || rsiNow < StrategyOptions.RsiMin)
            {
                result.Rejection = RejectionReason.NoBreakout;
                return result;
            }
            var stopB = last.Close + atrB * StrategyOptions.BreakStopAtr;
            var stopPctB = (stopB - last.Close) / last.Close;
            if (stopPctB > StrategyOptions.MaxStopPercent || stopPctB < StrategyOptions.MinStopPercent)
            {
                result.Rejection = RejectionReason.StopLossError;
                return result;
            }
            result.IsSignal = true;
            result.Signal = "🔴 SELL (short) - Breakdown dei minimi a " + n + " giorni";
            result.Indicators["StopLoss"] = stopB;
            result.Indicators["ATR"] = atrB;
            result.Indicators["SignalStrength"] = (priorLow - last.Close) / atrB + last.Volume / avgVolume;
            return result;
        }

        // 2) Rimbalzo recente verso l'EMA20 (senza superare l'EMA50 oltre la soglia) con RSI oltre soglia
        bool pullback = false;
        for (int back = 1; back <= pullbackLookback; back++)
        {
            var c = candles[candles.Count - 1 - back];
            if (c.High >= E20(back) && c.High <= E50(back) * StrategyOptions.PullbackMaxAboveSlow && Rsi(back) > StrategyOptions.RsiPullback)
            {
                pullback = true;
                break;
            }
        }
        if (!pullback)
        {
            result.Rejection = RejectionReason.NoBreakout;
            return result;
        }

        // 3) Ripartenza al ribasso, RSI in calo ma non ipervenduto
        bool reversal = last.Close < last.Open && last.Close < e20 && last.Close < prev.Low;
        bool rsiOk = rsiNow >= StrategyOptions.RsiMin && rsiNow < Rsi(1);
        if (!reversal || !rsiOk)
        {
            result.Rejection = RejectionReason.RsiExtreme;
            return result;
        }

        // Stop sopra lo swing high recente, con buffer ATR
        var atr = CalculateAtr(candles, StrategyOptions.AtrPeriod);
        if (StrategyOptions.MinReversalBodyAtr > 0 && (last.Open - last.Close) < atr * StrategyOptions.MinReversalBodyAtr)
        {
            result.Rejection = RejectionReason.RsiExtreme;
            return result;
        }
        var stop = candles.Skip(candles.Count - StrategyOptions.SwingLookback).Max(c => c.High) + atr * StrategyOptions.AtrStopBuffer;
        var stopDistance = stop - last.Close;
        if (stopDistance <= 0 || stopDistance / last.Close > StrategyOptions.MaxStopPercent || stopDistance / last.Close < StrategyOptions.MinStopPercent)
        {
            result.Rejection = RejectionReason.StopLossError;
            return result;
        }

        result.IsSignal = true;
        result.Signal = "🔴 SELL (short) - Swing Trading Short (rimbalzo EMA20 + ripartenza ribassista)";
        result.Indicators["StopLoss"] = stop;
        result.Indicators["ATR"] = atr;
        // Più forte = trend più marcato (distanza EMA20/EMA50) e ripartenza più decisa (RSI basso)
        result.Indicators["SignalStrength"] = (e50 - e20) / e50 * 100m + (100m - rsiNow) / 10m;
        return result;
    }

    private static decimal CalculateAtr(List<Candle> candles, int period)
    {
        var trs = new List<decimal>();
        for (int i = candles.Count - period; i < candles.Count; i++)
        {
            var c = candles[i];
            var prevClose = candles[i - 1].Close;
            trs.Add(Math.Max(c.High - c.Low, Math.Max(Math.Abs(c.High - prevClose), Math.Abs(c.Low - prevClose))));
        }
        return trs.Average();
    }
}
