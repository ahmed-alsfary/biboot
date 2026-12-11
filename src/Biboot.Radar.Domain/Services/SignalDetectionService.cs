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
        var detection = options.Detection;

        if (detection.EnablePump && TryBuildPump(snapshot, options, out var pump))
        {
            results.Add(pump);
        }

        if (detection.EnableDump && TryBuildDump(snapshot, options, out var dump))
        {
            results.Add(dump);
        }

        if (detection.EnableSqueeze && TryBuildSqueeze(snapshot, options, out var squeeze))
        {
            results.Add(squeeze);
        }

        var hasActionableClassic = results.Any(r =>
            r.Side is SignalSide.Long or SignalSide.Short &&
            r.Kind is SignalKind.EarlyPump or SignalKind.EarlyDump
                or SignalKind.ShortSqueeze or SignalKind.LongSqueeze);

        var allowScalp = !options.ScalpMomentum.OnlyWhenNoClassicSignal || !hasActionableClassic;
        if (allowScalp && TryBuildMomentumScalp(snapshot, options, out var scalp))
        {
            results.Add(scalp);
        }

        if (TryBuildFailedRallyShort(snapshot, options, out var failedRally))
        {
            results.Add(failedRally);
        }

        if (TryBuildCascadeFlushShort(snapshot, options, out var cascade))
        {
            results.Add(cascade);
        }

        if (TryBuildCrowdedFadeShort(snapshot, options, out var crowdedFade))
        {
            results.Add(crowdedFade);
        }

        if (TryBuildTrendBreakout(snapshot, options, out var trendBreakout))
        {
            results.Add(trendBreakout);
        }

        if (TryBuildRangeMeanReversion(snapshot, options, out var rangeMeanReversion))
        {
            results.Add(rangeMeanReversion);
        }

        if (TryBuildTrendPullback(snapshot, options, out var trendPullback))
        {
            results.Add(trendPullback);
        }

        if (TryBuildFlowPressure(snapshot, options, out var flowPressure))
        {
            results.Add(flowPressure);
        }

        if (TryBuildPumpFadeShort(snapshot, options, out var pumpFade))
        {
            results.Add(pumpFade);
        }

        if (TryBuildPumpChaseLong(snapshot, options, out var pumpChase))
        {
            results.Add(pumpChase);
        }

        if (TryBuildFibBounceShort(snapshot, options, out var fibBounce))
        {
            results.Add(fibBounce);
        }

        if (TryBuildFibDumpLong(snapshot, options, out var fibDumpLong))
        {
            results.Add(fibDumpLong);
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

    private bool TryBuildMomentumScalp(MarketSnapshot s, RadarOptions options, out EvaluatedSignal signal)
    {
        signal = null!;
        var cfg = options.ScalpMomentum;
        if (!cfg.Enabled || !s.HasGaplessHistory)
        {
            return false;
        }

        if (cfg.MaxSpreadPercent > 0 && s.SpreadPercent > cfg.MaxSpreadPercent)
        {
            return false;
        }

        if (cfg.MinQuoteVolume24h > 0 && s.QuoteVolume24h > 0 && s.QuoteVolume24h < cfg.MinQuoteVolume24h)
        {
            return false;
        }

        var absMove1m = Math.Abs(s.PriceChange1mPercent);
        var absMove5m = Math.Abs(s.PriceChange5mPercent);
        var volumeAccel = s.VolumeRatio5m <= 0 ? 0m : s.VolumeRatio1m / s.VolumeRatio5m;
        var volumeOk =
            s.VolumeRatio1m >= cfg.VolumeRatio1mMin &&
            s.VolumeRatio5m >= cfg.VolumeRatio5mMin &&
            s.TradeCountRatio >= cfg.TradeCountRatioMin &&
            volumeAccel >= cfg.VolumeAccelerationMin;

        if (!volumeOk ||
            absMove1m < cfg.PriceChange1mMinAbs ||
            absMove1m > cfg.PriceChange1mMaxAbs ||
            absMove5m < cfg.PriceChange5mMinAbs)
        {
            return false;
        }

        // 1m and 5m must agree on direction (continuation, not a one-bar spike).
        var trendAligned =
            (s.PriceChange1mPercent > 0 && s.PriceChange5mPercent > 0) ||
            (s.PriceChange1mPercent < 0 && s.PriceChange5mPercent < 0);
        if (!trendAligned)
        {
            return false;
        }

        var longPosOk = !cfg.RequirePositioningConfirm || !s.HasPositioning ||
                        s.TakerBuySellRatio == 0m || s.TakerBuySellRatio >= 1.05m;
        var shortPosOk = !cfg.RequirePositioningConfirm || !s.HasPositioning ||
                         s.TakerBuySellRatio == 0m || s.TakerBuySellRatio <= 0.95m;

        var longOiOk = !cfg.RequireOiConfirm || s.OpenInterestChange5mPercent >= cfg.OpenInterestChange5mMin;
        // Shorts: new shorts (OI up) or longs flushing (OI down) both OK if |OI| clears floor.
        var shortOiOk = !cfg.RequireOiConfirm ||
                        s.OpenInterestChange5mPercent >= cfg.OpenInterestChange5mMin ||
                        s.OpenInterestChange5mPercent <= -cfg.OpenInterestChange5mMin;

        var longFlow =
            s.PriceChange1mPercent > 0 &&
            s.TakerBuyRatio >= cfg.TakerBuyRatioLongMin &&
            s.BtcChange1mPercent > cfg.BtcCrash1mPercent &&
            (!cfg.PreferBreakout || s.BrokeLocalResistance) &&
            longOiOk &&
            longPosOk;

        var shortFlow =
            s.PriceChange1mPercent < 0 &&
            s.TakerBuyRatio <= cfg.TakerBuyRatioShortMax &&
            s.BtcChange1mPercent < cfg.BtcSpike1mPercent &&
            (!cfg.PreferBreakout || s.BrokeLocalSupport) &&
            shortOiOk &&
            shortPosOk;

        if (!longFlow && !shortFlow)
        {
            return false;
        }

        var isLong = longFlow && (!shortFlow || s.TakerBuyRatio >= 55m);
        var score = isLong ? _scoring.ScoreLong(s, options) : _scoring.ScoreShort(s, options);

        // Reward clean structure + expanding impulse.
        if (isLong && s.BrokeLocalResistance)
        {
            score.PriceStructure = Math.Min(options.Scoring.PriceStructureMax, score.PriceStructure + 3);
        }

        if (!isLong && s.BrokeLocalSupport)
        {
            score.PriceStructure = Math.Min(options.Scoring.PriceStructureMax, score.PriceStructure + 3);
        }

        if (volumeAccel >= 1.5m)
        {
            score.VolumeAnomaly = Math.Min(options.Scoring.VolumeAnomalyMax, score.VolumeAnomaly + 2);
        }

        if (score.Total < cfg.MinScore)
        {
            return false;
        }

        var tier = _scoring.Classify(score.Total, options.Scoring);
        // Scalps are alert-only: skip Watch / Ignore noise.
        if (tier is SignalTier.Ignore or SignalTier.Watch)
        {
            return false;
        }

        var levels = BuildScalpLevels(s, isLong, cfg);
        var bits = new List<string>
        {
            "Momentum scalp",
            $"Δ1m {s.PriceChange1mPercent:0.00}%",
            $"Δ5m {s.PriceChange5mPercent:0.00}%",
            $"Vol {s.VolumeRatio1m:0.0}×/{s.VolumeRatio5m:0.0}×",
            $"Accel {volumeAccel:0.00}×",
            $"TBR {s.TakerBuyRatio:0.0}%",
            $"OI5m {s.OpenInterestChange5mPercent:0.00}%"
        };
        if (isLong && s.BrokeLocalResistance)
        {
            bits.Add("broke resistance");
        }

        if (!isLong && s.BrokeLocalSupport)
        {
            bits.Add("broke support");
        }

        signal = new EvaluatedSignal
        {
            Symbol = s.Symbol,
            Side = isLong ? SignalSide.Long : SignalSide.Short,
            Kind = isLong ? SignalKind.MomentumScalpLong : SignalKind.MomentumScalpShort,
            Tier = tier,
            Score = score,
            Snapshot = s,
            Entry = levels.Entry,
            StopLoss = levels.StopLoss,
            TakeProfit1 = levels.Tp1,
            TakeProfit2 = levels.Tp2,
            TakeProfit3 = levels.Tp3,
            TimeStopMinutes = cfg.TimeStopMinutes,
            Reason = string.Join(" · ", bits) + "."
        };
        return true;
    }

    private bool TryBuildFailedRallyShort(MarketSnapshot s, RadarOptions options, out EvaluatedSignal signal)
    {
        signal = null!;
        var cfg = options.FailedRallyShort;
        if (!cfg.Enabled || !s.HasGaplessHistory)
        {
            return false;
        }

        if (cfg.MaxSpreadPercent > 0 && s.SpreadPercent > cfg.MaxSpreadPercent)
        {
            return false;
        }

        if (cfg.MinQuoteVolume24h > 0 && s.QuoteVolume24h > 0 && s.QuoteVolume24h < cfg.MinQuoteVolume24h)
        {
            return false;
        }

        // 1) Rally footprint on 5m, then 1m fade.
        if (s.PriceChange5mPercent < cfg.RallyMove5mMin || s.PriceChange1mPercent > cfg.FadeMove1mMax)
        {
            return false;
        }

        // 2) Still elevated participation from the pump, but buyers lost control.
        if (s.VolumeRatio5m < cfg.VolumeRatio5mMin ||
            s.TradeCountRatio < cfg.TradeCountRatioMin ||
            s.TakerBuyRatio > cfg.TakerBuyRatioMax)
        {
            return false;
        }

        // 3) Leverage unwinding (OI drop) — core failed-rally tell.
        if (s.OpenInterestChange5mPercent > -cfg.OiDrop5mMin)
        {
            return false;
        }

        // 4) Distance from local high: fade, not late chase.
        if (s.SwingHigh <= 0 || s.LastPrice <= 0)
        {
            return false;
        }

        var offHighPct = (s.SwingHigh - s.LastPrice) / s.SwingHigh * 100m;
        if (offHighPct < cfg.RetraceFromHighMinPercent || offHighPct > cfg.RetraceFromHighMaxPercent)
        {
            return false;
        }

        // Structure: prefer local support break; else require a clearer 1m fade.
        if (cfg.RequireStructureBreak && !s.BrokeLocalSupport && s.PriceChange1mPercent > -0.12m)
        {
            return false;
        }

        if (s.BtcChange1mPercent >= cfg.BtcSpike1mPercent)
        {
            return false;
        }

        if (cfg.MinFundingRate != 0m && s.FundingRate < cfg.MinFundingRate)
        {
            return false;
        }

        var score = _scoring.ScoreShort(s, options);

        // Reward OI flush + reject of highs.
        if (s.OpenInterestChange5mPercent <= -cfg.OiDrop5mMin * 1.5m)
        {
            score.OpenInterest = Math.Min(options.Scoring.OpenInterestMax, score.OpenInterest + 3);
        }

        if (s.BrokeLocalSupport)
        {
            score.PriceStructure = Math.Min(options.Scoring.PriceStructureMax, score.PriceStructure + 3);
        }

        if (s.TakerBuyRatio <= 35m)
        {
            score.TakerPressure = Math.Min(options.Scoring.TakerPressureMax, score.TakerPressure + 2);
        }

        if (score.Total < cfg.MinScore)
        {
            return false;
        }

        var tier = _scoring.Classify(score.Total, options.Scoring);
        if (tier is SignalTier.Ignore or SignalTier.Watch)
        {
            return false;
        }

        var levels = BuildShortRiskLevels(
            s,
            cfg.StopPercent,
            cfg.AtrStopMultiplier,
            cfg.Tp1RMultiple,
            cfg.Tp2RMultiple,
            cfg.Tp3RMultiple,
            preferSwingHighStop: true);
        var bits = new List<string>
        {
            "Failed rally short",
            $"Δ5m {s.PriceChange5mPercent:0.00}%",
            $"Δ1m {s.PriceChange1mPercent:0.00}%",
            $"OI5m {s.OpenInterestChange5mPercent:0.00}%",
            $"TBR {s.TakerBuyRatio:0.0}%",
            $"off-high {offHighPct:0.00}%"
        };
        if (s.BrokeLocalSupport)
        {
            bits.Add("broke support");
        }

        signal = new EvaluatedSignal
        {
            Symbol = s.Symbol,
            Side = SignalSide.Short,
            Kind = SignalKind.FailedRallyShort,
            Tier = tier,
            Score = score,
            Snapshot = s,
            Entry = levels.Entry,
            StopLoss = levels.StopLoss,
            TakeProfit1 = levels.Tp1,
            TakeProfit2 = levels.Tp2,
            TakeProfit3 = levels.Tp3,
            TimeStopMinutes = cfg.TimeStopMinutes,
            Reason = string.Join(" · ", bits) + "."
        };
        return true;
    }

    private bool TryBuildCascadeFlushShort(MarketSnapshot s, RadarOptions options, out EvaluatedSignal signal)
    {
        signal = null!;
        var cfg = options.CascadeFlushShort;
        if (!cfg.Enabled || !s.HasGaplessHistory)
        {
            return false;
        }

        if (cfg.MaxSpreadPercent > 0 && s.SpreadPercent > cfg.MaxSpreadPercent)
        {
            return false;
        }

        if (cfg.MinQuoteVolume24h > 0 && s.QuoteVolume24h > 0 && s.QuoteVolume24h < cfg.MinQuoteVolume24h)
        {
            return false;
        }

        // Active flush: price falling on both 1m and 5m, but not already nuked.
        if (s.PriceChange1mPercent > cfg.PriceChange1mMax ||
            s.PriceChange1mPercent < cfg.PriceChange1mFloor ||
            s.PriceChange5mPercent > cfg.PriceChange5mMax)
        {
            return false;
        }

        if (s.VolumeRatio1m < cfg.VolumeRatio1mMin ||
            s.VolumeRatio5m < cfg.VolumeRatio5mMin ||
            s.TradeCountRatio < cfg.TradeCountRatioMin ||
            s.TakerBuyRatio > cfg.TakerBuyRatioMax)
        {
            return false;
        }

        // Long liquidation proxy: OI collapsing with the dump.
        if (s.OpenInterestChange5mPercent > -cfg.OiDrop5mMin)
        {
            return false;
        }

        if (cfg.RequireSupportBreak && !s.BrokeLocalSupport)
        {
            return false;
        }

        if (s.BtcChange1mPercent >= cfg.BtcSpike1mPercent)
        {
            return false;
        }

        var score = _scoring.ScoreShort(s, options);
        if (s.OpenInterestChange5mPercent <= -cfg.OiDrop5mMin * 1.4m)
        {
            score.OpenInterest = Math.Min(options.Scoring.OpenInterestMax, score.OpenInterest + 4);
        }

        if (s.VolumeRatio1m >= cfg.VolumeRatio1mMin * 1.25m)
        {
            score.VolumeAnomaly = Math.Min(options.Scoring.VolumeAnomalyMax, score.VolumeAnomaly + 2);
        }

        if (s.BrokeLocalSupport)
        {
            score.PriceStructure = Math.Min(options.Scoring.PriceStructureMax, score.PriceStructure + 2);
        }

        if (score.Total < cfg.MinScore)
        {
            return false;
        }

        var tier = _scoring.Classify(score.Total, options.Scoring);
        if (tier is SignalTier.Ignore or SignalTier.Watch)
        {
            return false;
        }

        var levels = BuildShortRiskLevels(
            s,
            cfg.StopPercent,
            cfg.AtrStopMultiplier,
            cfg.Tp1RMultiple,
            cfg.Tp2RMultiple,
            cfg.Tp3RMultiple,
            preferSwingHighStop: false);

        signal = new EvaluatedSignal
        {
            Symbol = s.Symbol,
            Side = SignalSide.Short,
            Kind = SignalKind.CascadeFlushShort,
            Tier = tier,
            Score = score,
            Snapshot = s,
            Entry = levels.Entry,
            StopLoss = levels.StopLoss,
            TakeProfit1 = levels.Tp1,
            TakeProfit2 = levels.Tp2,
            TakeProfit3 = levels.Tp3,
            TimeStopMinutes = cfg.TimeStopMinutes,
            Reason =
                $"Cascade flush short · Δ1m {s.PriceChange1mPercent:0.00}% · Δ5m {s.PriceChange5mPercent:0.00}% · " +
                $"OI5m {s.OpenInterestChange5mPercent:0.00}% · Vol {s.VolumeRatio1m:0.0}× · TBR {s.TakerBuyRatio:0.0}%."
        };
        return true;
    }

    private bool TryBuildCrowdedFadeShort(MarketSnapshot s, RadarOptions options, out EvaluatedSignal signal)
    {
        signal = null!;
        var cfg = options.CrowdedFadeShort;
        if (!cfg.Enabled || !s.HasGaplessHistory)
        {
            return false;
        }

        if (cfg.MaxSpreadPercent > 0 && s.SpreadPercent > cfg.MaxSpreadPercent)
        {
            return false;
        }

        if (cfg.MinQuoteVolume24h > 0 && s.QuoteVolume24h > 0 && s.QuoteVolume24h < cfg.MinQuoteVolume24h)
        {
            return false;
        }

        // Funding alone is not enough — require crowded + unwind confirmation.
        if (s.FundingRate < cfg.MinFundingRate ||
            s.OpenInterestChange5mPercent > -cfg.OiDrop5mMin ||
            s.TakerBuyRatio > cfg.TakerBuyRatioMax)
        {
            return false;
        }

        if (s.VolumeRatio5m < cfg.VolumeRatio5mMin || s.TradeCountRatio < cfg.TradeCountRatioMin)
        {
            return false;
        }

        // Price must be rolling over, not mid-pump and not already dumped.
        if (s.PriceChange1mPercent > cfg.FadeMove1mMax ||
            s.PriceChange5mPercent > cfg.RallyMove5mMax ||
            s.PriceChange5mPercent < cfg.DumpMove5mFloor)
        {
            return false;
        }

        if (s.SwingHigh <= 0 || s.LastPrice <= 0)
        {
            return false;
        }

        var offHighPct = (s.SwingHigh - s.LastPrice) / s.SwingHigh * 100m;
        if (offHighPct < cfg.RetraceFromHighMinPercent || offHighPct > cfg.RetraceFromHighMaxPercent)
        {
            return false;
        }

        if (s.BtcChange1mPercent >= cfg.BtcSpike1mPercent)
        {
            return false;
        }

        if (cfg.PreferCrowdedRetail && s.HasPositioning)
        {
            var crowdedRetail = s.GlobalLongAccount >= cfg.MinGlobalLongAccount;
            var topFading = s.TopTraderLongShortRatio > 0 && s.TopTraderLongShortRatio < 1.0m;
            if (!crowdedRetail && !topFading)
            {
                return false;
            }
        }

        var score = _scoring.ScoreShort(s, options);
        if (s.FundingRate >= cfg.MinFundingRate * 1.5m)
        {
            score.MarketConfirmation = Math.Min(options.Scoring.MarketConfirmationMax, score.MarketConfirmation + 2);
        }

        if (s.HasPositioning && s.GlobalLongAccount >= cfg.MinGlobalLongAccount)
        {
            score.MarketConfirmation = Math.Min(options.Scoring.MarketConfirmationMax, score.MarketConfirmation + 2);
        }

        if (s.OpenInterestChange5mPercent <= -cfg.OiDrop5mMin * 1.5m)
        {
            score.OpenInterest = Math.Min(options.Scoring.OpenInterestMax, score.OpenInterest + 2);
        }

        if (score.Total < cfg.MinScore)
        {
            return false;
        }

        var tier = _scoring.Classify(score.Total, options.Scoring);
        if (tier is SignalTier.Ignore or SignalTier.Watch)
        {
            return false;
        }

        var levels = BuildShortRiskLevels(
            s,
            cfg.StopPercent,
            cfg.AtrStopMultiplier,
            cfg.Tp1RMultiple,
            cfg.Tp2RMultiple,
            cfg.Tp3RMultiple,
            preferSwingHighStop: true);

        signal = new EvaluatedSignal
        {
            Symbol = s.Symbol,
            Side = SignalSide.Short,
            Kind = SignalKind.CrowdedFadeShort,
            Tier = tier,
            Score = score,
            Snapshot = s,
            Entry = levels.Entry,
            StopLoss = levels.StopLoss,
            TakeProfit1 = levels.Tp1,
            TakeProfit2 = levels.Tp2,
            TakeProfit3 = levels.Tp3,
            TimeStopMinutes = cfg.TimeStopMinutes,
            Reason =
                $"Crowded fade short · funding {s.FundingRate:0.0000} · OI5m {s.OpenInterestChange5mPercent:0.00}% · " +
                $"TBR {s.TakerBuyRatio:0.0}% · off-high {offHighPct:0.00}%."
        };
        return true;
    }

    private bool TryBuildTrendBreakout(MarketSnapshot s, RadarOptions options, out EvaluatedSignal signal)
    {
        signal = null!;
        var cfg = options.TrendBreakout;
        if (!cfg.Enabled || !s.HasTrendBreakoutContext)
        {
            return false;
        }

        if (cfg.MaxSpreadPercent > 0 && s.SpreadPercent > cfg.MaxSpreadPercent)
        {
            return false;
        }

        if (cfg.MinQuoteVolume24h > 0 && s.QuoteVolume24h > 0 && s.QuoteVolume24h < cfg.MinQuoteVolume24h)
        {
            return false;
        }

        if (s.VolumeRatio15m < cfg.MinVolumeRatio15m)
        {
            return false;
        }

        var longOk =
            cfg.EnableLong &&
            s.BrokeDonchianHigh15m &&
            s.BtcChange1mPercent > cfg.BtcCrash1mPercent &&
            (!cfg.RequireTrendFilter || (s.TrendUp15m && (cfg.TrendSma1hPeriod <= 0 || s.TrendUp1h)));

        var shortOk =
            cfg.EnableShort &&
            s.BrokeDonchianLow15m &&
            s.BtcChange1mPercent < cfg.BtcSpike1mPercent &&
            (!cfg.RequireTrendFilter || (s.TrendDown15m && (cfg.TrendSma1hPeriod <= 0 || s.TrendDown1h)));

        if (!longOk && !shortOk)
        {
            return false;
        }

        // Prefer the side that matches the breakout; if both (rare), use 15m direction.
        var isLong = longOk && (!shortOk || s.PriceChange15mPercent >= 0m);

        // Avoid chasing after an already extended breakout candle.
        var channelEdge = isLong ? s.DonchianHigh15m : s.DonchianLow15m;
        if (channelEdge > 0 && cfg.MaxExtensionFromBreakoutPercent > 0)
        {
            var extensionPct = Math.Abs(s.LastPrice - channelEdge) / channelEdge * 100m;
            if (extensionPct > cfg.MaxExtensionFromBreakoutPercent)
            {
                return false;
            }
        }

        var score = isLong ? _scoring.ScoreLong(s, options) : _scoring.ScoreShort(s, options);
        score.PriceStructure = Math.Min(options.Scoring.PriceStructureMax, score.PriceStructure + 4);
        if (s.VolumeRatio15m >= cfg.MinVolumeRatio15m * 1.4m)
        {
            score.VolumeAnomaly = Math.Min(options.Scoring.VolumeAnomalyMax, score.VolumeAnomaly + 3);
        }

        if ((isLong && s.TrendUp1h) || (!isLong && s.TrendDown1h))
        {
            score.MarketConfirmation = Math.Min(
                options.Scoring.MarketConfirmationMax,
                score.MarketConfirmation + 2);
        }

        if (cfg.MinScore > 0 && score.Total < cfg.MinScore)
        {
            return false;
        }

        var tier = _scoring.Classify(score.Total, options.Scoring);
        if (cfg.MinScore > 0 && tier is (SignalTier.Ignore or SignalTier.Watch))
        {
            return false;
        }

        // Bakeoff/report (MinScore=0): structural breakout is the gate; promote weak score tiers.
        if (cfg.MinScore <= 0 && tier is (SignalTier.Ignore or SignalTier.Watch))
        {
            tier = SignalTier.Potential;
        }
        else if (tier is SignalTier.Ignore)
        {
            return false;
        }

        var levels = BuildTrendBreakoutLevels(s, isLong, cfg);
        signal = new EvaluatedSignal
        {
            Symbol = s.Symbol,
            Side = isLong ? SignalSide.Long : SignalSide.Short,
            Kind = isLong ? SignalKind.TrendBreakoutLong : SignalKind.TrendBreakoutShort,
            Tier = tier,
            Score = score,
            Snapshot = s,
            Entry = levels.Entry,
            StopLoss = levels.StopLoss,
            TakeProfit1 = levels.Tp1,
            TakeProfit2 = levels.Tp2,
            TakeProfit3 = levels.Tp3,
            TimeStopMinutes = cfg.TimeStopMinutes,
            Reason =
                $"Trend breakout 15m · Donchian{(isLong ? " high" : " low")} · " +
                $"SMA15m {s.Sma15m:0.####} · SMA1h {s.Sma1h:0.####} · " +
                $"Vol15m {s.VolumeRatio15m:0.00}× · Δ15m {s.PriceChange15mPercent:0.00}%."
        };
        return true;
    }

    private static (decimal Entry, decimal StopLoss, decimal Tp1, decimal Tp2, decimal Tp3) BuildTrendBreakoutLevels(
        MarketSnapshot s,
        bool isLong,
        TrendBreakoutOptions cfg)
    {
        var entry = s.LastPrice;
        var atrBase = s.Atr15m > 0 ? s.Atr15m : s.Atr;
        var atrStop = atrBase * cfg.AtrStopMultiplier;
        var pctStop = entry * (cfg.StopPercent / 100m);
        var riskDistance = Math.Max(atrStop, pctStop);

        // Prefer structural invalidation beyond the opposite Donchian edge when tighter risk is too shallow.
        if (isLong && s.DonchianLow15m > 0 && s.DonchianLow15m < entry)
        {
            riskDistance = Math.Max(riskDistance, entry - s.DonchianLow15m);
        }
        else if (!isLong && s.DonchianHigh15m > entry)
        {
            riskDistance = Math.Max(riskDistance, s.DonchianHigh15m - entry);
        }

        if (riskDistance <= 0)
        {
            riskDistance = entry * 0.018m;
        }

        if (isLong)
        {
            return (
                entry,
                entry - riskDistance,
                entry + riskDistance * cfg.Tp1RMultiple,
                entry + riskDistance * cfg.Tp2RMultiple,
                entry + riskDistance * cfg.Tp3RMultiple);
        }

        return (
            entry,
            entry + riskDistance,
            entry - riskDistance * cfg.Tp1RMultiple,
            entry - riskDistance * cfg.Tp2RMultiple,
            entry - riskDistance * cfg.Tp3RMultiple);
    }

    private bool TryBuildRangeMeanReversion(MarketSnapshot s, RadarOptions options, out EvaluatedSignal signal)
    {
        signal = null!;
        var cfg = options.RangeMeanReversion;
        if (!cfg.Enabled || !s.HasRangeMeanReversionContext)
        {
            return false;
        }

        if (cfg.MaxSpreadPercent > 0 && s.SpreadPercent > cfg.MaxSpreadPercent)
        {
            return false;
        }

        if (cfg.MinQuoteVolume24h > 0 && s.QuoteVolume24h > 0 && s.QuoteVolume24h < cfg.MinQuoteVolume24h)
        {
            return false;
        }

        // Regime: quiet / non-trending only.
        if (s.Adx5m > cfg.MaxAdx5m || s.VolumeRatio5m > cfg.MaxVolumeRatio5m)
        {
            return false;
        }

        var tol = s.BbMid5m > 0
            ? s.BbMid5m * (cfg.BandTouchTolerancePercent / 100m)
            : 0m;

        var longOk =
            cfg.EnableLong &&
            s.LastPrice <= s.BbLower5m + tol &&
            s.Rsi5m <= cfg.RsiLongMax &&
            s.BtcChange1mPercent > cfg.BtcCrash1mPercent;

        var shortOk =
            cfg.EnableShort &&
            s.LastPrice >= s.BbUpper5m - tol &&
            s.Rsi5m >= cfg.RsiShortMin &&
            s.BtcChange1mPercent < cfg.BtcSpike1mPercent;

        if (!longOk && !shortOk)
        {
            return false;
        }

        var isLong = longOk && (!shortOk || s.Rsi5m <= 100m - s.Rsi5m);

        var score = isLong ? _scoring.ScoreLong(s, options) : _scoring.ScoreShort(s, options);
        score.PriceStructure = Math.Min(options.Scoring.PriceStructureMax, score.PriceStructure + 3);
        if (s.Adx5m <= cfg.MaxAdx5m * 0.75m)
        {
            score.MarketConfirmation = Math.Min(
                options.Scoring.MarketConfirmationMax,
                score.MarketConfirmation + 2);
        }

        if (score.Total < cfg.MinScore)
        {
            return false;
        }

        var tier = _scoring.Classify(score.Total, options.Scoring);
        if (tier is SignalTier.Ignore or SignalTier.Watch)
        {
            return false;
        }

        var levels = BuildRangeMeanReversionLevels(s, isLong, cfg);
        signal = new EvaluatedSignal
        {
            Symbol = s.Symbol,
            Side = isLong ? SignalSide.Long : SignalSide.Short,
            Kind = isLong ? SignalKind.RangeMeanReversionLong : SignalKind.RangeMeanReversionShort,
            Tier = tier,
            Score = score,
            Snapshot = s,
            Entry = levels.Entry,
            StopLoss = levels.StopLoss,
            TakeProfit1 = levels.Tp1,
            TakeProfit2 = levels.Tp2,
            TakeProfit3 = levels.Tp3,
            TimeStopMinutes = cfg.TimeStopMinutes,
            Reason =
                $"Range mean-reversion 5m · {(isLong ? "lower BB" : "upper BB")} · " +
                $"RSI {s.Rsi5m:0.0} · ADX {s.Adx5m:0.0} · VR5 {s.VolumeRatio5m:0.00}×."
        };
        return true;
    }

    private static (decimal Entry, decimal StopLoss, decimal Tp1, decimal Tp2, decimal Tp3) BuildRangeMeanReversionLevels(
        MarketSnapshot s,
        bool isLong,
        RangeMeanReversionOptions cfg)
    {
        var entry = s.LastPrice;
        var atrBase = s.Atr5m > 0 ? s.Atr5m : s.Atr;
        var atrStop = atrBase * cfg.AtrStopMultiplier;
        var pctStop = entry * (cfg.StopPercent / 100m);
        var riskDistance = Math.Max(atrStop, pctStop);

        // Structural: stop beyond the outer band (stricter invalidation).
        if (isLong && s.BbLower5m > 0 && s.BbLower5m < entry)
        {
            riskDistance = Math.Max(riskDistance, entry - s.BbLower5m + atrBase * 0.25m);
        }
        else if (!isLong && s.BbUpper5m > entry)
        {
            riskDistance = Math.Max(riskDistance, s.BbUpper5m - entry + atrBase * 0.25m);
        }

        var maxRisk = entry * (cfg.MaxStopPercent / 100m);
        if (maxRisk > 0 && riskDistance > maxRisk)
        {
            riskDistance = maxRisk;
        }

        if (riskDistance <= 0)
        {
            riskDistance = entry * 0.012m;
        }

        if (isLong)
        {
            return (
                entry,
                entry - riskDistance,
                entry + riskDistance * cfg.Tp1RMultiple,
                entry + riskDistance * cfg.Tp2RMultiple,
                entry + riskDistance * cfg.Tp3RMultiple);
        }

        return (
            entry,
            entry + riskDistance,
            entry - riskDistance * cfg.Tp1RMultiple,
            entry - riskDistance * cfg.Tp2RMultiple,
            entry - riskDistance * cfg.Tp3RMultiple);
    }

    private bool TryBuildTrendPullback(MarketSnapshot s, RadarOptions options, out EvaluatedSignal signal)
    {
        signal = null!;
        var cfg = options.TrendPullback;
        if (!cfg.Enabled || !s.HasTrendPullbackContext || s.Ema20_15m <= 0)
        {
            return false;
        }

        if (cfg.MaxSpreadPercent > 0 && s.SpreadPercent > cfg.MaxSpreadPercent)
        {
            return false;
        }

        if (cfg.MinQuoteVolume24h > 0 && s.QuoteVolume24h > 0 && s.QuoteVolume24h < cfg.MinQuoteVolume24h)
        {
            return false;
        }

        if (cfg.RejectDonchianBreakout && (s.BrokeDonchianHigh15m || s.BrokeDonchianLow15m))
        {
            return false;
        }

        var distPct = Math.Abs(s.LastPrice - s.Ema20_15m) / s.Ema20_15m * 100m;
        if (distPct > cfg.MaxDistanceToEmaPercent)
        {
            return false;
        }

        var longOk =
            cfg.EnableLong &&
            (!cfg.Require1hTrend || s.TrendUp1h) &&
            s.LastPrice >= s.Ema20_15m * (1m - cfg.MaxDistanceToEmaPercent / 100m) &&
            s.LastPrice <= s.Ema20_15m * (1m + cfg.MaxDistanceToEmaPercent / 100m) &&
            s.Rsi15m >= cfg.RsiLongMin &&
            s.Rsi15m <= cfg.RsiLongMax &&
            s.TakerBuyRatio >= cfg.TakerBuyRatioLongMin &&
            s.BtcChange1mPercent > cfg.BtcCrash1mPercent;

        var shortOk =
            cfg.EnableShort &&
            (!cfg.Require1hTrend || s.TrendDown1h) &&
            s.LastPrice >= s.Ema20_15m * (1m - cfg.MaxDistanceToEmaPercent / 100m) &&
            s.LastPrice <= s.Ema20_15m * (1m + cfg.MaxDistanceToEmaPercent / 100m) &&
            s.Rsi15m <= cfg.RsiShortMax &&
            s.Rsi15m >= cfg.RsiShortMin &&
            s.TakerBuyRatio <= cfg.TakerBuyRatioShortMax &&
            s.BtcChange1mPercent < cfg.BtcSpike1mPercent;

        // Prefer pullbacks that are on the correct side of EMA for the trend bias.
        if (longOk && s.LastPrice > s.Ema20_15m * 1.002m && s.Rsi15m > 55m)
        {
            // Already extended above EMA with firm RSI — leave for breakout/scalp.
            longOk = false;
        }

        if (shortOk && s.LastPrice < s.Ema20_15m * 0.998m && s.Rsi15m < 45m)
        {
            shortOk = false;
        }

        if (!longOk && !shortOk)
        {
            return false;
        }

        var isLong = longOk && (!shortOk || s.TrendUp1h);

        var score = isLong ? _scoring.ScoreLong(s, options) : _scoring.ScoreShort(s, options);
        score.PriceStructure = Math.Min(options.Scoring.PriceStructureMax, score.PriceStructure + 4);
        if ((isLong && s.TrendUp1h) || (!isLong && s.TrendDown1h))
        {
            score.MarketConfirmation = Math.Min(
                options.Scoring.MarketConfirmationMax,
                score.MarketConfirmation + 3);
        }

        if (score.Total < cfg.MinScore)
        {
            return false;
        }

        var tier = _scoring.Classify(score.Total, options.Scoring);
        // Bakeoff/report mode (MinScore=0): allow Watch; still reject Ignore.
        if (cfg.MinScore > 0 && tier is (SignalTier.Ignore or SignalTier.Watch))
        {
            return false;
        }

        if (tier is SignalTier.Ignore)
        {
            return false;
        }

        var levels = BuildTrendPullbackLevels(s, isLong, cfg);
        signal = new EvaluatedSignal
        {
            Symbol = s.Symbol,
            Side = isLong ? SignalSide.Long : SignalSide.Short,
            Kind = isLong ? SignalKind.TrendPullbackLong : SignalKind.TrendPullbackShort,
            Tier = tier == SignalTier.Watch ? SignalTier.Potential : tier,
            Score = score,
            Snapshot = s,
            Entry = levels.Entry,
            StopLoss = levels.StopLoss,
            TakeProfit1 = levels.Tp1,
            TakeProfit2 = levels.Tp2,
            TakeProfit3 = levels.Tp3,
            TimeStopMinutes = cfg.TimeStopMinutes,
            Reason =
                $"Trend pullback 15m · EMA20 {s.Ema20_15m:0.####} · " +
                $"RSI15 {s.Rsi15m:0.0} · SMA1h {s.Sma1h:0.####} · " +
                $"dist {distPct:0.00}% · TBR {s.TakerBuyRatio:0.0}%."
        };
        return true;
    }

    private static (decimal Entry, decimal StopLoss, decimal Tp1, decimal Tp2, decimal Tp3) BuildTrendPullbackLevels(
        MarketSnapshot s,
        bool isLong,
        TrendPullbackOptions cfg)
    {
        var entry = s.LastPrice;
        var atrBase = s.Atr15m > 0 ? s.Atr15m : s.Atr;
        var atrStop = atrBase * cfg.AtrStopMultiplier;
        var pctStop = entry * (cfg.StopPercent / 100m);
        var riskDistance = Math.Max(atrStop, pctStop);

        // Invalidate beyond EMA + ATR pad, or opposite Donchian when available.
        if (isLong)
        {
            if (s.Ema20_15m > 0 && s.Ema20_15m < entry)
            {
                riskDistance = Math.Max(riskDistance, entry - s.Ema20_15m + atrBase * 0.35m);
            }

            if (s.DonchianLow15m > 0 && s.DonchianLow15m < entry)
            {
                riskDistance = Math.Max(riskDistance, entry - s.DonchianLow15m);
            }
        }
        else
        {
            if (s.Ema20_15m > entry)
            {
                riskDistance = Math.Max(riskDistance, s.Ema20_15m - entry + atrBase * 0.35m);
            }

            if (s.DonchianHigh15m > entry)
            {
                riskDistance = Math.Max(riskDistance, s.DonchianHigh15m - entry);
            }
        }

        if (riskDistance <= 0)
        {
            riskDistance = entry * 0.015m;
        }

        if (isLong)
        {
            return (
                entry,
                entry - riskDistance,
                entry + riskDistance * cfg.Tp1RMultiple,
                entry + riskDistance * cfg.Tp2RMultiple,
                entry + riskDistance * cfg.Tp3RMultiple);
        }

        return (
            entry,
            entry + riskDistance,
            entry - riskDistance * cfg.Tp1RMultiple,
            entry - riskDistance * cfg.Tp2RMultiple,
            entry - riskDistance * cfg.Tp3RMultiple);
    }

    private static IReadOnlyList<EvaluatedSignal> ResolveConflicts(List<EvaluatedSignal> signals)
    {
        if (signals.Count <= 1)
        {
            return signals;
        }

        static int ClassicPriority(SignalKind kind) => kind switch
        {
            SignalKind.FlowPressureLong or SignalKind.FlowPressureShort => 5,
            SignalKind.PumpFadeShort => 5,
            SignalKind.PumpChaseLong => 5,
            SignalKind.Ma7BounceLong => 5,
            SignalKind.FibBounceShort => 5,
            SignalKind.FibDumpLong => 5,
            SignalKind.CascadeFlushShort => 4,
            SignalKind.FailedRallyShort => 3,
            SignalKind.CrowdedFadeShort => 3,
            SignalKind.TrendBreakoutLong or SignalKind.TrendBreakoutShort => 3,
            SignalKind.TrendPullbackLong or SignalKind.TrendPullbackShort => 3,
            SignalKind.RangeMeanReversionLong or SignalKind.RangeMeanReversionShort => 2,
            SignalKind.EarlyPump or SignalKind.EarlyDump => 2,
            SignalKind.ShortSqueeze or SignalKind.LongSqueeze => 2,
            SignalKind.MomentumScalpLong or SignalKind.MomentumScalpShort => 1,
            _ => 0
        };

        // Prefer actionable Long/Short, then higher score, then structural shorts over scalp.
        var best = signals
            .OrderByDescending(s => s.Side != SignalSide.Watch)
            .ThenByDescending(s => s.Score.Total)
            .ThenByDescending(s => ClassicPriority(s.Kind))
            .First();

        // Hard rule: never emit conflicting Long and Short for same symbol at once.
        return [best];
    }

    private static (decimal Entry, decimal StopLoss, decimal Tp1, decimal Tp2, decimal Tp3) BuildShortRiskLevels(
        MarketSnapshot s,
        decimal stopPercent,
        decimal atrStopMultiplier,
        decimal tp1R,
        decimal tp2R,
        decimal tp3R,
        bool preferSwingHighStop)
    {
        var entry = s.LastPrice;
        var atrStop = s.Atr * atrStopMultiplier;
        var pctStop = entry * (stopPercent / 100m);
        var riskDistance = Math.Max(atrStop, pctStop);

        if (preferSwingHighStop && s.SwingHigh > entry)
        {
            var structureRisk = s.SwingHigh - entry + Math.Max(atrStop * 0.25m, entry * 0.001m);
            riskDistance = Math.Max(riskDistance, structureRisk);
        }

        if (riskDistance <= 0)
        {
            riskDistance = entry * 0.0055m;
        }

        var stop = entry + riskDistance;
        return (
            entry,
            stop,
            entry - riskDistance * tp1R,
            entry - riskDistance * tp2R,
            entry - riskDistance * tp3R);
    }

    private bool TryBuildFlowPressure(MarketSnapshot s, RadarOptions options, out EvaluatedSignal signal)
    {
        signal = null!;
        var cfg = options.FlowPressure;
        if (!cfg.Enabled || !s.HasGaplessHistory)
        {
            return false;
        }

        // Regime kill: short-only books block BTC spikes; long-only books block BTC crashes.
        if (cfg.EnableLong && !cfg.EnableShort)
        {
            if (s.BtcChange5mPercent <= -Math.Abs(cfg.BtcCrash5mPercent))
            {
                return false;
            }
        }
        else if (s.BtcChange5mPercent >= cfg.BtcKill5mPercent)
        {
            return false;
        }

        if (cfg.MaxSpreadPercent > 0 && s.SpreadPercent > cfg.MaxSpreadPercent)
        {
            return false;
        }

        if (cfg.MinQuoteVolume24h > 0 && s.QuoteVolume24h > 0 && s.QuoteVolume24h < cfg.MinQuoteVolume24h)
        {
            return false;
        }

        var abs1 = Math.Abs(s.PriceChange1mPercent);
        var abs5 = Math.Abs(s.PriceChange5mPercent);
        var volumeAccel = s.VolumeRatio5m <= 0 ? 0m : s.VolumeRatio1m / s.VolumeRatio5m;
        if (s.VolumeRatio1m < cfg.VolumeRatio1mMin ||
            s.VolumeRatio5m < cfg.VolumeRatio5mMin ||
            s.TradeCountRatio < cfg.TradeCountRatioMin ||
            volumeAccel < cfg.VolumeAccelerationMin ||
            abs1 < cfg.PriceChange1mMinAbs ||
            abs1 > cfg.PriceChange1mMaxAbs ||
            abs5 < cfg.PriceChange5mMinAbs)
        {
            return false;
        }

        // Continuation: reject lone 1m spikes without 5m follow-through.
        if (abs5 < abs1 * 0.65m)
        {
            return false;
        }

        if (cfg.RequireAlignedWindows)
        {
            var aligned =
                (s.PriceChange1mPercent > 0 && s.PriceChange5mPercent > 0) ||
                (s.PriceChange1mPercent < 0 && s.PriceChange5mPercent < 0);
            if (!aligned)
            {
                return false;
            }
        }

        // Closed 15m required when align is on — no soft-pass on missing/zero.
        if (cfg.Require15mAlign)
        {
            if (s.PriceChange15mPercent == 0m)
            {
                return false;
            }

            var aligned15 =
                (s.PriceChange1mPercent > 0 && s.PriceChange15mPercent > 0) ||
                (s.PriceChange1mPercent < 0 && s.PriceChange15mPercent < 0);
            if (!aligned15)
            {
                return false;
            }
        }

        // Short-only path (EnableLong is off in attempt 5).
        var shortOk =
            cfg.EnableShort &&
            s.PriceChange1mPercent < 0 &&
            s.TakerBuyRatio <= cfg.TakerBuyRatioShortMax &&
            s.BtcChange1mPercent < cfg.BtcSpike1mPercent &&
            (!cfg.RequireStructureBreak || s.BrokeLocalSupport) &&
            // Squeeze / funding filters
            s.PriceChange24hPercent <= cfg.MaxPriceChange24hPercentForShort &&
            s.FundingRate > cfg.MinFundingRateForShort;

        var longOk =
            cfg.EnableLong &&
            s.PriceChange1mPercent > 0 &&
            s.TakerBuyRatio >= cfg.TakerBuyRatioLongMin &&
            (!cfg.RequireStructureBreak || s.BrokeLocalResistance);

        if (!longOk && !shortOk)
        {
            return false;
        }

        var isLong = longOk && !shortOk;
        var longEdge = s.TakerBuyRatio - 50m;
        var shortEdge = 50m - s.TakerBuyRatio;
        if (longOk && shortOk)
        {
            isLong = longEdge >= shortEdge;
        }

        // Clear one-sided tape.
        var extremityGate = isLong ? longEdge : shortEdge;
        if (extremityGate < 23m)
        {
            return false;
        }

        // Score is report-only — never a gate.
        var score = isLong ? _scoring.ScoreLong(s, options) : _scoring.ScoreShort(s, options);
        var extremity = isLong ? longEdge : shortEdge;
        if (extremity >= 25m)
        {
            score.TakerPressure = Math.Min(options.Scoring.TakerPressureMax, score.TakerPressure + 7);
        }
        else if (extremity >= 20m)
        {
            score.TakerPressure = Math.Min(options.Scoring.TakerPressureMax, score.TakerPressure + 5);
        }

        if (volumeAccel >= 1.5m)
        {
            score.VolumeAnomaly = Math.Min(options.Scoring.VolumeAnomalyMax, score.VolumeAnomaly + 3);
        }

        if ((isLong && s.BrokeLocalResistance) || (!isLong && s.BrokeLocalSupport))
        {
            score.PriceStructure = Math.Min(options.Scoring.PriceStructureMax, score.PriceStructure + 3);
        }

        var tier = _scoring.Classify(score.Total, options.Scoring);
        var levels = BuildFlowPressureLevels(s, isLong, cfg);
        signal = new EvaluatedSignal
        {
            Symbol = s.Symbol,
            Side = isLong ? SignalSide.Long : SignalSide.Short,
            Kind = isLong ? SignalKind.FlowPressureLong : SignalKind.FlowPressureShort,
            Tier = tier,
            Score = score,
            Snapshot = s,
            Entry = levels.Entry,
            StopLoss = levels.StopLoss,
            TakeProfit1 = levels.Tp1,
            TakeProfit2 = levels.Tp2,
            TakeProfit3 = levels.Tp3,
            TimeStopMinutes = cfg.TimeStopMinutes,
            Reason =
                $"Flow pressure {(isLong ? "BUY" : "SELL")} · TBR {s.TakerBuyRatio:0.0}% · " +
                $"Δ1m {s.PriceChange1mPercent:0.00}% · Δ5m {s.PriceChange5mPercent:0.00}% · Δ15m {s.PriceChange15mPercent:0.00}% · " +
                $"Vol {s.VolumeRatio1m:0.0}×/{s.VolumeRatio5m:0.0}× · Accel {volumeAccel:0.00}× · " +
                $"Trades {s.TradeCountRatio:0.0}× · score {score.Total} (report) · " +
                $"OI5m {s.OpenInterestChange5mPercent:0.00}% (log-only) · fund {s.FundingRate:0.0000} · Δ24h {s.PriceChange24hPercent:0.1}%."
        };
        return true;
    }

    private bool TryBuildFibDumpLong(MarketSnapshot s, RadarOptions options, out EvaluatedSignal signal)
    {
        signal = null!;
        var cfg = options.FibDumpLong;
        if (!cfg.Enabled || !s.HasGaplessHistory || s.LastPrice <= 0)
        {
            return false;
        }

        if (cfg.MaxSpreadPercent > 0 && s.SpreadPercent > cfg.MaxSpreadPercent)
        {
            return false;
        }

        if (s.PriceChange24hPercent > -cfg.MinImpulsePercent)
        {
            return false;
        }

        if (cfg.RequireBullishReject && s.PriceChange15mPercent < 0)
        {
            return false;
        }

        var entry = s.LastPrice;
        var swingHigh = s.SwingHigh > entry ? s.SwingHigh : entry * (1m + cfg.MinImpulsePercent / 100m);
        var swingLow = s.SwingLow > 0 && s.SwingLow < entry ? s.SwingLow : entry * (1m - 0.02m);
        if (swingHigh <= swingLow)
        {
            return false;
        }

        var range = swingHigh - swingLow;
        var zoneHi = swingLow + cfg.EntryFibMax * range;
        if (entry > zoneHi)
        {
            return false;
        }

        var stop = swingLow * (1m - Math.Max(0m, cfg.StopBufferPercent) / 100m);
        var tp = swingLow + cfg.TakeProfitFib * range;
        if (entry <= stop || entry >= tp)
        {
            return false;
        }

        var score = _scoring.ScoreLong(s, options);
        score.PriceStructure = Math.Min(options.Scoring.PriceStructureMax, score.PriceStructure + 5);
        var tier = _scoring.Classify(score.Total, options.Scoring);
        if (cfg.MinScore <= 0 && tier is (SignalTier.Ignore or SignalTier.Watch))
        {
            tier = SignalTier.Potential;
        }
        else if (tier is SignalTier.Ignore)
        {
            return false;
        }

        signal = new EvaluatedSignal
        {
            Symbol = s.Symbol,
            Side = SignalSide.Long,
            Kind = SignalKind.FibDumpLong,
            Tier = tier,
            Score = score,
            Snapshot = s,
            Entry = entry,
            StopLoss = stop,
            TakeProfit1 = tp,
            TakeProfit2 = tp,
            TakeProfit3 = tp,
            TimeStopMinutes = cfg.TimeStopMinutes,
            Reason =
                $"Fib-dump LONG · buy ≤{cfg.EntryFibMax:0.###} · TP {cfg.TakeProfitFib:0.###} of dump · SL under low."
        };
        return true;
    }

    private bool TryBuildFibBounceShort(MarketSnapshot s, RadarOptions options, out EvaluatedSignal signal)
    {
        signal = null!;
        var cfg = options.FibBounceShort;
        if (!cfg.Enabled || !s.HasGaplessHistory || s.LastPrice <= 0)
        {
            return false;
        }

        if (cfg.MaxSpreadPercent > 0 && s.SpreadPercent > cfg.MaxSpreadPercent)
        {
            return false;
        }

        if (cfg.MinQuoteVolume24h > 0 && s.QuoteVolume24h > 0 && s.QuoteVolume24h < cfg.MinQuoteVolume24h)
        {
            return false;
        }

        // Live path needs a clear dump then bounce; approximate with 24h dump + weak bounce tape.
        if (s.PriceChange24hPercent > -cfg.MinImpulsePercent)
        {
            return false;
        }

        if (cfg.RequireBearishReject && s.PriceChange15mPercent > 0)
        {
            return false;
        }

        var entry = s.LastPrice;
        var swingHigh = s.SwingHigh > entry ? s.SwingHigh : entry * (1m + cfg.MinImpulsePercent / 100m);
        var swingLow = s.SwingLow > 0 && s.SwingLow < entry ? s.SwingLow : entry * (1m - cfg.MinImpulsePercent / 200m);
        if (swingHigh <= swingLow)
        {
            return false;
        }

        var range = swingHigh - swingLow;
        var zoneLo = swingLow + cfg.EntryFibMin * range;
        var zoneHi = swingLow + cfg.EntryFibMax * range;
        if (entry < zoneLo || entry > zoneHi)
        {
            return false;
        }

        var stop = swingLow + cfg.StopFibLevel * range;
        var tp = Math.Max(entry * 0.001m, swingLow - (cfg.TakeProfitExtension - 1m) * range);
        if (entry >= stop || entry <= tp)
        {
            return false;
        }

        var score = _scoring.ScoreShort(s, options);
        score.PriceStructure = Math.Min(options.Scoring.PriceStructureMax, score.PriceStructure + 5);
        var tier = _scoring.Classify(score.Total, options.Scoring);
        if (cfg.MinScore <= 0 && tier is (SignalTier.Ignore or SignalTier.Watch))
        {
            tier = SignalTier.Potential;
        }
        else if (tier is SignalTier.Ignore)
        {
            return false;
        }

        if (cfg.MinScore > 0 && score.Total < cfg.MinScore)
        {
            return false;
        }

        signal = new EvaluatedSignal
        {
            Symbol = s.Symbol,
            Side = SignalSide.Short,
            Kind = SignalKind.FibBounceShort,
            Tier = tier,
            Score = score,
            Snapshot = s,
            Entry = entry,
            StopLoss = stop,
            TakeProfit1 = tp,
            TakeProfit2 = tp,
            TakeProfit3 = tp,
            TimeStopMinutes = cfg.TimeStopMinutes,
            Reason =
                $"Fib-bounce SHORT · dump impulse · entry {cfg.EntryFibMin:0.###}–{cfg.EntryFibMax:0.###} · " +
                $"SL {cfg.StopFibLevel:0.###} · TP ext {cfg.TakeProfitExtension:0.###}."
        };
        return true;
    }

    private bool TryBuildPumpChaseLong(MarketSnapshot s, RadarOptions options, out EvaluatedSignal signal)
    {
        signal = null!;
        var cfg = options.PumpChaseLong;
        if (!cfg.Enabled || !s.HasGaplessHistory || s.LastPrice <= 0)
        {
            return false;
        }

        if (cfg.MaxSpreadPercent > 0 && s.SpreadPercent > cfg.MaxSpreadPercent)
        {
            return false;
        }

        if (cfg.MinQuoteVolume24h > 0 && s.QuoteVolume24h > 0 && s.QuoteVolume24h < cfg.MinQuoteVolume24h)
        {
            return false;
        }

        if (s.PriceChange24hPercent < cfg.MinPump24hPercent)
        {
            return false;
        }

        if (cfg.MaxPump24hPercent > 0 && s.PriceChange24hPercent > cfg.MaxPump24hPercent)
        {
            return false;
        }

        var entry = s.LastPrice;
        var stopFrac = Math.Max(0.01m, cfg.StopPctOfPrice);
        var tp1Frac = Math.Max(0.01m, cfg.TakeProfit1PctOfPrice);
        var tp2Frac = Math.Max(tp1Frac, cfg.TakeProfit2PctOfPrice);
        var scaleFrac = Math.Clamp(cfg.Tp1ScaleOutFraction, 0.05m, 0.95m);
        var stop = entry * (1m - stopFrac);
        var tp1 = entry * (1m + tp1Frac);
        var tp2 = entry * (1m + tp2Frac);
        if (stop <= 0 || tp1 <= entry || tp2 < tp1)
        {
            return false;
        }

        var score = _scoring.ScoreLong(s, options);
        score.PriceStructure = Math.Min(options.Scoring.PriceStructureMax, score.PriceStructure + 8);
        var tier = _scoring.Classify(score.Total, options.Scoring);
        if (cfg.MinScore <= 0 && tier is (SignalTier.Ignore or SignalTier.Watch))
        {
            tier = SignalTier.Potential;
        }
        else if (tier is SignalTier.Ignore)
        {
            return false;
        }

        if (cfg.MinScore > 0 && score.Total < cfg.MinScore)
        {
            return false;
        }

        signal = new EvaluatedSignal
        {
            Symbol = s.Symbol,
            Side = SignalSide.Long,
            Kind = SignalKind.PumpChaseLong,
            Tier = tier,
            Score = score,
            Snapshot = s,
            Entry = entry,
            StopLoss = stop,
            TakeProfit1 = tp1,
            TakeProfit2 = tp2,
            TakeProfit3 = tp2,
            TimeStopMinutes = cfg.TimeStopMinutes,
            Reason = cfg.StopStepPercent > 0 && cfg.StopScaleOutFraction > 0
                ? $"Pump-chase LONG · Δ24h {s.PriceChange24hPercent:0.1}% ≥ {cfg.MinPump24hPercent:0.#}% · " +
                  $"stepped SL each −{cfg.StopStepPercent * 100m:0.#}% close " +
                  $"{Math.Clamp(cfg.StopScaleOutFraction, 0.05m, 0.50m) * 100m:0.#}% until −{stopFrac * 100m:0.#}% · " +
                  $"TP1 +{tp1Frac * 100m:0.#}% ({scaleFrac * 100m:0.#}% size) · TP2 +{tp2Frac * 100m:0.#}%."
                : $"Pump-chase LONG · Δ24h {s.PriceChange24hPercent:0.1}% ≥ {cfg.MinPump24hPercent:0.#}% · " +
                  $"SL −{stopFrac * 100m:0.#}% · TP1 +{tp1Frac * 100m:0.#}% ({scaleFrac * 100m:0.#}% size) · " +
                  $"TP2 +{tp2Frac * 100m:0.#}%."
        };
        return true;
    }

    private bool TryBuildPumpFadeShort(MarketSnapshot s, RadarOptions options, out EvaluatedSignal signal)
    {
        signal = null!;
        var cfg = options.PumpFadeShort;
        if (!cfg.Enabled || !s.HasGaplessHistory || s.LastPrice <= 0)
        {
            return false;
        }

        if (cfg.MaxSpreadPercent > 0 && s.SpreadPercent > cfg.MaxSpreadPercent)
        {
            return false;
        }

        if (cfg.MinQuoteVolume24h > 0 && s.QuoteVolume24h > 0 && s.QuoteVolume24h < cfg.MinQuoteVolume24h)
        {
            return false;
        }

        // Live path: require elevated 24h pump + stalled tape (BT uses full arm→exhaust state machine).
        if (s.PriceChange24hPercent < cfg.MinPump24hPercent)
        {
            return false;
        }

        if (cfg.RequirePumpExhaustion)
        {
            if (s.PriceChange15mPercent > cfg.MaxPullback15mPercent)
            {
                return false;
            }

            if (s.BrokeLocalResistance)
            {
                return false;
            }

            if (s.SwingHigh > 0)
            {
                var offPeak = (s.SwingHigh - s.LastPrice) / s.SwingHigh * 100m;
                if (offPeak < cfg.MinPullbackFromPeakPercent)
                {
                    return false;
                }
            }
        }

        // Live MA gate: price must be below 15m EMA (cross confirmation needs series; BT enforces cross).
        if (cfg.EntryMaPeriod15m > 0 && s.Ema20_15m > 0 && s.LastPrice >= s.Ema20_15m)
        {
            return false;
        }

        var entry = s.LastPrice;
        var stopFrac = Math.Max(0.01m, cfg.StopPctOfPrice);
        var tpFrac = Math.Max(0.01m, cfg.TakeProfitPctOfPrice);
        var stop = entry * (1m + stopFrac);
        var tp = Math.Max(entry * 0.001m, entry * (1m - tpFrac));

        var score = _scoring.ScoreShort(s, options);
        score.PriceStructure = Math.Min(options.Scoring.PriceStructureMax, score.PriceStructure + 6);
        var tier = _scoring.Classify(score.Total, options.Scoring);
        if (cfg.MinScore <= 0 && tier is (SignalTier.Ignore or SignalTier.Watch))
        {
            tier = SignalTier.Potential;
        }
        else if (tier is SignalTier.Ignore)
        {
            return false;
        }

        if (cfg.MinScore > 0 && score.Total < cfg.MinScore)
        {
            return false;
        }

        signal = new EvaluatedSignal
        {
            Symbol = s.Symbol,
            Side = SignalSide.Short,
            Kind = SignalKind.PumpFadeShort,
            Tier = tier,
            Score = score,
            Snapshot = s,
            Entry = entry,
            StopLoss = stop,
            TakeProfit1 = tp,
            TakeProfit2 = tp,
            TakeProfit3 = tp,
            TimeStopMinutes = cfg.TimeStopMinutes,
            Reason = cfg.NoHardStop
                ? $"Pump-fade SHORT · armed Δ24h {s.PriceChange24hPercent:0.1}% · cool/stall Δ15m {s.PriceChange15mPercent:0.00}% · " +
                  $"no SL · no pyramid · TP −{tpFrac * 100m:0.#}% from stall."
                : $"Pump-fade SHORT · armed Δ24h {s.PriceChange24hPercent:0.1}% · stall Δ15m {s.PriceChange15mPercent:0.00}% · " +
                  $"SL +{stopFrac * 100m:0.#}% / TP −{tpFrac * 100m:0.#}% from stall."
        };
        return true;
    }

    private static (decimal Entry, decimal StopLoss, decimal Tp1, decimal Tp2, decimal Tp3) BuildFlowPressureLevels(
        MarketSnapshot s,
        bool isLong,
        FlowPressureOptions cfg)
    {
        var entry = s.LastPrice;
        var slipBps = s.QuoteVolume24h >= cfg.HighLiquidityQuoteVolume24h
            ? cfg.SlippageBpsHighLiquidity
            : cfg.SlippageBpsLowLiquidity;
        var costFrac = (cfg.FeeBpsRoundTrip + slipBps) / 10_000m; // C as fraction of price
        var costStop = entry * costFrac * cfg.StopCostMultiple;   // 6×C
        var atr = s.Atr5m > 0 ? s.Atr5m : s.Atr;
        var atrStop = atr * cfg.AtrStopMultiplier;
        var riskDistance = Math.Max(atrStop, costStop);
        if (riskDistance <= 0)
        {
            riskDistance = entry * 0.011m;
        }

        if (cfg.UseSwingStopBand)
        {
            var minStop = entry * Math.Max(0.005m, cfg.SwingStopMinPct);
            var maxStop = entry * Math.Max(minStop / entry + 0.001m, cfg.SwingStopMaxPct);
            riskDistance = Math.Clamp(riskDistance, minStop, maxStop);
        }
        else
        {
            // Scalp band implied by cost math (~1.1%–1.7%).
            riskDistance = Math.Clamp(riskDistance, entry * 0.011m, entry * 0.017m);
        }

        if (isLong)
        {
            return (
                entry,
                entry - riskDistance,
                entry + riskDistance * cfg.Tp1RMultiple,
                entry + riskDistance * cfg.Tp2RMultiple,
                entry + riskDistance * cfg.Tp3RMultiple);
        }

        return (
            entry,
            entry + riskDistance,
            entry - riskDistance * cfg.Tp1RMultiple,
            entry - riskDistance * cfg.Tp2RMultiple,
            entry - riskDistance * cfg.Tp3RMultiple);
    }

    private static (decimal Entry, decimal StopLoss, decimal Tp1, decimal Tp2, decimal Tp3) BuildScalpLevels(
        MarketSnapshot s,
        bool isLong,
        ScalpMomentumOptions cfg)
    {
        var entry = s.LastPrice;
        var atrStop = s.Atr * cfg.AtrStopMultiplier;
        var pctStop = entry * (cfg.StopPercent / 100m);
        var riskDistance = Math.Max(atrStop, pctStop);
        if (riskDistance <= 0)
        {
            riskDistance = entry * 0.0055m;
        }

        var stop = isLong ? entry - riskDistance : entry + riskDistance;
        if (isLong)
        {
            return (
                entry,
                stop,
                entry + riskDistance * cfg.Tp1RMultiple,
                entry + riskDistance * cfg.Tp2RMultiple,
                entry + riskDistance * cfg.Tp3RMultiple);
        }

        return (
            entry,
            stop,
            entry - riskDistance * cfg.Tp1RMultiple,
            entry - riskDistance * cfg.Tp2RMultiple,
            entry - riskDistance * cfg.Tp3RMultiple);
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
