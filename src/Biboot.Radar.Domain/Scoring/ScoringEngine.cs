using Biboot.Radar.Domain.Enums;
using Biboot.Radar.Domain.Options;

namespace Biboot.Radar.Domain.Scoring;

public sealed class ScoringEngine
{
    public SignalTier Classify(int score, ScoringOptions options) => score switch
    {
        _ when score >= options.ExceptionalMin => SignalTier.Exceptional,
        _ when score >= options.StrongMin => SignalTier.Strong,
        _ when score >= options.PotentialMin => SignalTier.Potential,
        _ when score >= options.WatchMin => SignalTier.Watch,
        _ => SignalTier.Ignore
    };

    public ScoreBreakdown ScoreLong(MarketSnapshot s, RadarOptions options)
    {
        var cfg = options.Scoring;
        var det = options.Detection;

        return new ScoreBreakdown
        {
            VolumeAnomaly = ScoreVolume(s.VolumeRatio1m, s.VolumeRatio5m, cfg.VolumeAnomalyMax, det),
            TakerPressure = ScoreTakerLong(s.TakerBuyRatio, cfg.TakerPressureMax, det),
            OpenInterest = ScoreOi(s.OpenInterestChange5mPercent, cfg.OpenInterestMax, det, requireIncrease: true),
            PriceStructure = ScorePriceLong(s, cfg.PriceStructureMax, det),
            MarketConfirmation = ScoreMarketLong(s, cfg.MarketConfirmationMax, det),
            Liquidity = ScoreLiquidity(s, cfg.LiquidityMax, options.Universe)
        };
    }

    public ScoreBreakdown ScoreShort(MarketSnapshot s, RadarOptions options)
    {
        var cfg = options.Scoring;
        var det = options.Detection;

        return new ScoreBreakdown
        {
            VolumeAnomaly = ScoreVolume(s.VolumeRatio1m, s.VolumeRatio5m, cfg.VolumeAnomalyMax, det),
            TakerPressure = ScoreTakerShort(s.TakerBuyRatio, cfg.TakerPressureMax, det),
            OpenInterest = ScoreOi(
                s.OpenInterestChange5mPercent,
                cfg.OpenInterestMax,
                det,
                requireIncrease: options.Detection.RequireOiIncreaseForDump),
            PriceStructure = ScorePriceShort(s, cfg.PriceStructureMax, det),
            MarketConfirmation = ScoreMarketShort(s, cfg.MarketConfirmationMax, det),
            Liquidity = ScoreLiquidity(s, cfg.LiquidityMax, options.Universe)
        };
    }

    private static int ScoreVolume(decimal vr1, decimal vr5, int max, PumpDumpOptions det)
    {
        if (vr1 < det.VolumeRatio1mMin || vr5 < det.VolumeRatio5mMin)
        {
            return 0;
        }

        var strength = Math.Min(1m, (vr1 / 8m + vr5 / 5m) / 2m);
        return (int)Math.Round(max * strength);
    }

    private static int ScoreTakerLong(decimal tbr, int max, PumpDumpOptions det)
    {
        if (tbr < det.TakerBuyRatioLongMin)
        {
            return 0;
        }

        var strength = Math.Clamp((tbr - 50m) / 40m, 0m, 1m);
        return (int)Math.Round(max * strength);
    }

    private static int ScoreTakerShort(decimal tbr, int max, PumpDumpOptions det)
    {
        if (tbr > det.TakerBuyRatioShortMax)
        {
            return 0;
        }

        var strength = Math.Clamp((50m - tbr) / 40m, 0m, 1m);
        return (int)Math.Round(max * strength);
    }

    private static int ScoreOi(decimal oiChange, int max, PumpDumpOptions det, bool requireIncrease)
    {
        if (requireIncrease && oiChange < det.OpenInterestChange5mMin)
        {
            return Math.Max(0, (int)Math.Round(max * 0.25m * Math.Clamp(oiChange / det.OpenInterestChange5mMin, 0m, 1m)));
        }

        if (!requireIncrease)
        {
            // Dump / liquidity event: falling OI + volume is often better than rising OI.
            if (det.PreferOiDropForDump && oiChange < 0)
            {
                return (int)Math.Round(max * Math.Clamp(0.55m + Math.Min(1m, Math.Abs(oiChange) / 4m) * 0.45m, 0.55m, 1m));
            }

            if (oiChange >= det.OpenInterestChange5mMin)
            {
                return (int)Math.Round(max * Math.Clamp(oiChange / 4m, 0.5m, 1m));
            }

            return oiChange < 0 ? (int)Math.Round(max * 0.4m) : (int)Math.Round(max * 0.45m);
        }

        return (int)Math.Round(max * Math.Clamp(oiChange / 4m, 0.4m, 1m));
    }

    private static int ScorePriceLong(MarketSnapshot s, int max, PumpDumpOptions det)
    {
        var abs = Math.Abs(s.PriceChange1mPercent);
        if (s.PriceChange1mPercent < det.PriceChange1mMinAbs || abs > det.PriceChange1mMaxAbs)
        {
            return 0;
        }

        var earlyBonus = 1m - (abs / det.PriceChange1mMaxAbs);
        var breakout = s.BrokeLocalResistance ? 1m : 0.7m;
        return (int)Math.Round(max * Math.Clamp(0.55m + earlyBonus * 0.25m, 0m, 1m) * breakout);
    }

    private static int ScorePriceShort(MarketSnapshot s, int max, PumpDumpOptions det)
    {
        var abs = Math.Abs(s.PriceChange1mPercent);
        if (s.PriceChange1mPercent > -det.PriceChange1mMinAbs || abs > det.PriceChange1mMaxAbs)
        {
            return 0;
        }

        var earlyBonus = 1m - (abs / det.PriceChange1mMaxAbs);
        var breakdown = s.BrokeLocalSupport ? 1m : 0.7m;
        return (int)Math.Round(max * Math.Clamp(0.55m + earlyBonus * 0.25m, 0m, 1m) * breakdown);
    }

    private static int ScoreMarketLong(MarketSnapshot s, int max, PumpDumpOptions det)
    {
        if (s.BtcChange1mPercent <= det.BtcCrash1mPercent)
        {
            return 0;
        }

        if (Math.Abs(s.FundingRate) >= det.ExtremeFundingAbs && s.FundingRate > 0)
        {
            return (int)Math.Round(max * 0.3m);
        }

        var tradeOk = s.TradeCountRatio >= det.TradeCountRatioMin ? 1m : 0.4m;
        var pos = 1m;
        if (s.HasPositioning)
        {
            // Prefer longs when retail is not extremely long already.
            if (s.GlobalLongAccount >= 0.65m)
            {
                pos = 0.55m;
            }
            else if (s.TakerBuySellRatio >= 1.1m)
            {
                pos = 1.1m;
            }
        }

        var external = 1m + s.ExternalLongConviction * 0.03m;
        return (int)Math.Round(Math.Min(max, max * tradeOk * pos * external));
    }

    private static int ScoreMarketShort(MarketSnapshot s, int max, PumpDumpOptions det)
    {
        if (s.BtcChange1mPercent >= det.BtcSpike1mPercent)
        {
            return 0;
        }

        // Crowded longs (high positive funding) supports dump thesis.
        var fundingBoost = s.FundingRate >= det.CrowdedLongFundingMin ? 1.15m :
            s.FundingRate >= det.ExtremeFundingAbs * 0.5m ? 1m : 0.7m;
        var tradeOk = s.TradeCountRatio >= det.TradeCountRatioMin ? 1m : 0.4m;

        var pos = 1m;
        if (s.HasPositioning)
        {
            if (s.GlobalLongAccount >= det.MinGlobalLongAccountForShort)
            {
                pos *= 1.2m;
            }

            if (det.BoostWhenTopTradersFadeLongs &&
                s.TopTraderLongShortRatio > 0 &&
                s.TopTraderLongShortRatio < 1m &&
                s.GlobalLongAccount >= 0.5m)
            {
                // Retail long while top traders lean short/less long.
                pos *= 1.25m;
            }

            if (s.TakerBuySellRatio > 0 && s.TakerBuySellRatio < 0.9m)
            {
                pos *= 1.1m;
            }
        }

        var external = 1m + s.ExternalShortConviction * 0.04m;
        return (int)Math.Round(Math.Min(max, max * fundingBoost * tradeOk * pos * external));
    }

    private static int ScoreLiquidity(MarketSnapshot s, int max, UniverseFilterOptions universe)
    {
        if (s.SpreadPercent > universe.MaxSpreadPercent || !s.HasGaplessHistory)
        {
            return 0;
        }

        var minVol = universe.MinQuoteVolume24hUsd > 0 ? universe.MinQuoteVolume24hUsd : 1_000_000m;
        var maxSpread = universe.MaxSpreadPercent > 0 ? universe.MaxSpreadPercent : 2m;
        var volScore = Math.Clamp(s.QuoteVolume24h / (minVol * 4m), 0.4m, 1m);
        var spreadScore = 1m - Math.Clamp(s.SpreadPercent / maxSpread, 0m, 1m) * 0.5m;
        return (int)Math.Round(max * volScore * spreadScore);
    }
}
