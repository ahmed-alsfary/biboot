namespace Biboot.Radar.Domain.Services;

/// <summary>
/// Informational position sizing helpers for dashboard display (not used for live execution in MVP).
/// </summary>
public static class PositionSizing
{
    public static decimal NotionalSize(decimal equity, decimal riskPercent, decimal stopDistancePercent)
    {
        if (equity <= 0 || riskPercent <= 0 || stopDistancePercent <= 0)
        {
            return 0m;
        }

        var riskAmount = equity * (riskPercent / 100m);
        return riskAmount / (stopDistancePercent / 100m);
    }

    public static decimal ApproxMargin(decimal notional, decimal leverage)
    {
        if (leverage <= 0)
        {
            return 0m;
        }

        return notional / leverage;
    }
}
