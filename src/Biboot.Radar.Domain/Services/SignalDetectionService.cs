using Biboot.Radar.Domain.Enums;
using Biboot.Radar.Domain.Options;
using Biboot.Radar.Domain.Scoring;

namespace Biboot.Radar.Domain.Services;

public sealed class SignalDetectionService
{
    private readonly ScoringEngine _scoring = new();

    public IReadOnlyList<EvaluatedSignal> Evaluate(MarketSnapshot snapshot, RadarOptions options)
    {
        var results = new List<EvaluatedSignal>();

        if (TryBuildPump(snapshot, options, out var pump))
        {
            results.Add(pump);
        }

        if (TryBuildDump(snapshot, options, out var dump))
        {
            results.Add(dump);
        }

        if (TryBuildSqueeze(snapshot, options, out var squeeze))
        {
            results.Add(squeeze);
        }

        return ResolveConflicts(results);
    }

    private bool TryBuildPump(MarketSnapshot s, RadarOptions options, out EvaluatedSignal signal)
    {
        signal = null!;
        var d = options.Detection;

        var passes =
            s.VolumeRatio1m >= d.VolumeRatio1mMin &&
            s.VolumeRatio5m >= d.VolumeRatio5mMin &&
            s.TakerBuyRatio >= d.TakerBuyRatioLongMin &&
            s.PriceChange1mPercent >= d.PriceChange1mMinAbs &&
            s.PriceChange1mPercent <= d.PriceChange1mMaxAbs &&
            s.OpenInterestChange5mPercent >= d.OpenInterestChange5mMin &&
            s.TradeCountRatio >= d.TradeCountRatioMin &&
            Math.Abs(s.FundingRate) < d.ExtremeFundingAbs &&
            s.BtcChange1mPercent > d.BtcCrash1mPercent &&
            s.HasGaplessHistory;

        if (!passes)
        {
            return false;
        }

        var score = _scoring.ScoreLong(s, options);
        var tier = _scoring.Classify(score.Total, options.Scoring);
        if (tier == SignalTier.Ignore)
        {
            return false;
        }

        var levels = BuildLevels(s, isLong: true, options.Risk);
        signal = new EvaluatedSignal
        {
            Symbol = s.Symbol,
            Side = tier == SignalTier.Watch ? SignalSide.Watch : SignalSide.Long,
            Kind = SignalKind.EarlyPump,
            Tier = tier,
            Score = score,
            Snapshot = s,
            Entry = levels.Entry,
            StopLoss = levels.StopLoss,
            TakeProfit1 = levels.Tp1,
            TakeProfit2 = levels.Tp2,
            TakeProfit3 = levels.Tp3,
            TimeStopMinutes = options.Risk.TimeStopMinutes,
            Reason = "Early pump: volume anomaly with taker-buy dominance before large move."
        };
        return true;
    }

    private bool TryBuildDump(MarketSnapshot s, RadarOptions options, out EvaluatedSignal signal)
    {
        signal = null!;
        var d = options.Detection;

        var oiOk = !d.RequireOiIncreaseForDump || s.OpenInterestChange5mPercent >= d.OpenInterestChange5mMin;
        var crowdedOk = !d.RequireCrowdedLongsForShort ||
                        s.FundingRate >= d.CrowdedLongFundingMin ||
                        (s.HasPositioning && s.GlobalLongAccount >= d.MinGlobalLongAccountForShort);
        var passes =
            s.VolumeRatio1m >= d.VolumeRatio1mMin &&
            s.VolumeRatio5m >= d.VolumeRatio5mMin &&
            s.TakerBuyRatio <= d.TakerBuyRatioShortMax &&
            s.PriceChange1mPercent <= -d.PriceChange1mMinAbs &&
            s.PriceChange1mPercent >= -d.PriceChange1mMaxAbs &&
            oiOk &&
            crowdedOk &&
            s.TradeCountRatio >= d.TradeCountRatioMin &&
            s.BtcChange1mPercent < d.BtcSpike1mPercent &&
            s.HasGaplessHistory;

        if (!passes)
        {
            return false;
        }

        var score = _scoring.ScoreShort(s, options);
        var tier = _scoring.Classify(score.Total, options.Scoring);
        if (tier == SignalTier.Ignore)
        {
            return false;
        }

        var reasonBits = new List<string> { "Early dump: sell pressure with volume spike while move is still early" };
        if (s.HasPositioning && s.GlobalLongAccount >= d.MinGlobalLongAccountForShort)
        {
            reasonBits.Add($"crowded longs {s.GlobalLongAccount:P0}");
        }

        if (s.OpenInterestChange5mPercent < 0)
        {
            reasonBits.Add($"OI drop {s.OpenInterestChange5mPercent:0.00}%");
        }

        if (s.ExternalShortConviction > 0 && !string.IsNullOrWhiteSpace(s.ExternalNote))
        {
            reasonBits.Add(s.ExternalNote);
        }

        var levels = BuildLevels(s, isLong: false, options.Risk);
        signal = new EvaluatedSignal
        {
            Symbol = s.Symbol,
            Side = tier == SignalTier.Watch ? SignalSide.Watch : SignalSide.Short,
            Kind = SignalKind.EarlyDump,
            Tier = tier,
            Score = score,
            Snapshot = s,
            Entry = levels.Entry,
            StopLoss = levels.StopLoss,
            TakeProfit1 = levels.Tp1,
            TakeProfit2 = levels.Tp2,
            TakeProfit3 = levels.Tp3,
            TimeStopMinutes = options.Risk.TimeStopMinutes,
            Reason = string.Join(" · ", reasonBits) + "."
        };
        return true;
    }

    private bool TryBuildSqueeze(MarketSnapshot s, RadarOptions options, out EvaluatedSignal signal)
    {
        signal = null!;
        var d = options.Detection;

        var crowdedLongs = s.FundingRate >= d.ExtremeFundingAbs;
        var crowdedShorts = s.FundingRate <= -d.ExtremeFundingAbs;
        var oiSpike = s.OpenInterestChange5mPercent >= d.SqueezeOiChange5mMin;
        var volumeOk = s.VolumeRatio1m >= d.VolumeRatio1mMin;

        if (!oiSpike || !volumeOk || s.BtcChange1mPercent <= d.BtcCrash1mPercent && crowdedShorts)
        {
            // Still allow evaluation below; hard fail only when no squeeze pattern.
        }

        EvaluatedSignal? candidate = null;

        // Short squeeze: crowded shorts + aggressive buy taker + rising price
        if (crowdedShorts && s.TakerBuyRatio >= d.TakerBuyRatioLongMin && s.PriceChange1mPercent > 0 && oiSpike && volumeOk)
        {
            var score = _scoring.ScoreLong(s, options);
            score.MarketConfirmation = Math.Min(options.Scoring.MarketConfirmationMax, score.MarketConfirmation + 2);
            var tier = _scoring.Classify(score.Total, options.Scoring);
            if (tier != SignalTier.Ignore)
            {
                var levels = BuildLevels(s, isLong: true, options.Risk);
                candidate = new EvaluatedSignal
                {
                    Symbol = s.Symbol,
                    Side = SignalSide.Long,
                    Kind = SignalKind.ShortSqueeze,
                    Tier = tier,
                    Score = score,
                    Snapshot = s,
                    Entry = levels.Entry,
                    StopLoss = levels.StopLoss,
                    TakeProfit1 = levels.Tp1,
                    TakeProfit2 = levels.Tp2,
                    TakeProfit3 = levels.Tp3,
                    TimeStopMinutes = options.Risk.TimeStopMinutes,
                    Reason = "Short squeeze candidate: extreme negative funding with buy aggression."
                };
            }
        }

        // Long squeeze: crowded longs + sell taker + falling price
        if (candidate is null && crowdedLongs && s.TakerBuyRatio <= d.TakerBuyRatioShortMax && s.PriceChange1mPercent < 0 && oiSpike && volumeOk)
        {
            var score = _scoring.ScoreShort(s, options);
            score.MarketConfirmation = Math.Min(options.Scoring.MarketConfirmationMax, score.MarketConfirmation + 2);
            var tier = _scoring.Classify(score.Total, options.Scoring);
            if (tier != SignalTier.Ignore)
            {
                var levels = BuildLevels(s, isLong: false, options.Risk);
                candidate = new EvaluatedSignal
                {
                    Symbol = s.Symbol,
                    Side = SignalSide.Short,
                    Kind = SignalKind.LongSqueeze,
                    Tier = tier,
                    Score = score,
                    Snapshot = s,
                    Entry = levels.Entry,
                    StopLoss = levels.StopLoss,
                    TakeProfit1 = levels.Tp1,
                    TakeProfit2 = levels.Tp2,
                    TakeProfit3 = levels.Tp3,
                    TimeStopMinutes = options.Risk.TimeStopMinutes,
                    Reason = "Long squeeze candidate: extreme positive funding with sell aggression."
                };
            }
        }

        if (candidate is null)
        {
            return false;
        }

        signal = candidate;
        return true;
    }

    private static IReadOnlyList<EvaluatedSignal> ResolveConflicts(List<EvaluatedSignal> signals)
    {
        if (signals.Count <= 1)
        {
            return signals;
        }

        // Prefer actionable Long/Short over Watch; then higher score; squeeze slightly preferred when tied.
        var best = signals
            .OrderByDescending(s => s.Side != SignalSide.Watch)
            .ThenByDescending(s => s.Score.Total)
            .ThenByDescending(s => s.Kind is SignalKind.ShortSqueeze or SignalKind.LongSqueeze)
            .First();

        // Hard rule: never emit conflicting Long and Short for same symbol at once.
        return [best];
    }

    private static (decimal Entry, decimal StopLoss, decimal Tp1, decimal Tp2, decimal Tp3) BuildLevels(
        MarketSnapshot s,
        bool isLong,
        RiskOptions risk)
    {
        var entry = s.LastPrice;
        var atrPad = s.Atr * risk.DefaultAtrMultiplier;

        decimal stop;
        if (isLong)
        {
            stop = Math.Min(s.SwingLow - atrPad, entry * 0.985m);
            if (stop >= entry)
            {
                stop = entry - Math.Max(atrPad, entry * 0.01m);
            }
        }
        else
        {
            stop = Math.Max(s.SwingHigh + atrPad, entry * 1.015m);
            if (stop <= entry)
            {
                stop = entry + Math.Max(atrPad, entry * 0.01m);
            }
        }

        var riskDistance = Math.Abs(entry - stop);
        if (riskDistance <= 0)
        {
            riskDistance = entry * 0.01m;
            stop = isLong ? entry - riskDistance : entry + riskDistance;
        }

        if (isLong)
        {
            return (entry, stop, entry + riskDistance, entry + 2m * riskDistance, entry + 3m * riskDistance);
        }

        return (entry, stop, entry - riskDistance, entry - 2m * riskDistance, entry - 3m * riskDistance);
    }
}
