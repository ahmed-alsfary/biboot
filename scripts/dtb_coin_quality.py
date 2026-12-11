#!/usr/bin/env python3
"""
Pre-entry coin quality gates for Double Top/Bottom (no PnL blacklist).

Checked at signal time using only data available up to entry:
  1) Trailing 24h quote volume (close × base vol from 5m bars)
  2) Listing maturity (enough history before entry)
  3) Structural junk reject (leveraged tokens, etc.)
  4) Optional: must be in curated "real/quality" base-asset set (L1/L2/majors/blue chips)

This avoids same-window PnL look-ahead. Volume/history are causal.
"""

from __future__ import annotations

from dataclasses import dataclass
from typing import List, Optional, Sequence, Set

# Leveraged / inverse style names — never trade as "real coin" swing setups
_JUNK_SUFFIXES = ("UP", "DOWN", "BULL", "BEAR")

# Obvious novelty/joke tickers (policy filter, not from BT PnL)
_JUNK_BASES = {
    "FARTCOIN",
    "USELESS",
    "JELLYJELLY",
    "BULLA",
    "BROCCOLI714",
    "MYRO",
    "SLERF",
    "PONKE",
    "HIPPO",
    "BAN",
    "NEIRO",
    "TURBO",
    "PEPE",
    "1000PEPE",
    "1000BONK",
    "1000FLOKI",
    "1000SHIB",
    "1000SATS",
    "1000RATS",
    "1000CAT",
    "1000CHEEMS",
    "1000000MOG",
    "1MBABYDOGE",
    "MEME",
    "TRUMP",
    "MELANIA",
    "PNUT",
    "GOAT",
    "MOODENG",
    "POPCAT",
    "WIF",
    "PENGU",
    "DOGS",
    "HMSTR",
    "NOT",
    "BRETT",
    "MEW",
    "ACT",
    "CHILLGUY",
}

# Curated "real / tradeable mid+ market" bases (majors, L1/L2, DeFi blue chips, infra)
# Used when require_quality_coin=True. Extend over time without using same-window PnL.
QUALITY_BASES: Set[str] = {
    # Majors
    "BTC",
    "ETH",
    "BNB",
    "SOL",
    "XRP",
    "ADA",
    "DOGE",  # mega-cap meme exception by liquidity/cap
    "TON",
    "TRX",
    "AVAX",
    "DOT",
    "LINK",
    "LTC",
    "BCH",
    "ATOM",
    "XLM",
    "XMR",
    "ETC",
    "FIL",
    "HBAR",
    "APT",
    "NEAR",
    "ICP",
    "SUI",
    "SEI",
    "INJ",
    "TIA",
    "STX",
    "ALGO",
    "VET",
    "EOS",
    "XTZ",
    "FLOW",
    "MINA",
    "KAS",
    "RUNE",
    # L2 / scaling
    "ARB",
    "OP",
    "MATIC",
    "POL",
    "STRK",
    "ZK",
    "MANTA",
    "BLAST",
    "SCROLL",
    "LINEA",
    # DeFi / infra blue chips
    "AAVE",
    "UNI",
    "MKR",
    "CRV",
    "LDO",
    "ENS",
    "COMP",
    "SNX",
    "1INCH",
    "DYDX",
    "GMX",
    "PENDLE",
    "JUP",
    "PYTH",
    "JTO",
    "ONDO",
    "ENA",
    "ETHFI",
    "EIGEN",
    "W",
    "ZRO",
    "WLD",
    "FET",
    "RENDER",
    "TAO",
    "AR",
    "GRT",
    "THETA",
    "AXS",
    "SAND",
    "MANA",
    "IMX",
    "GALA",
    "APE",
    "BEAM",
    "RONIN",
    "QNT",
    "CAKE",
    "SSV",
    "RPL",
    "FXS",
    "CVX",
    "BAL",
    "YFI",
    "SUSHI",
    # Exchange / payment / cash-like
    "OKB",
    "CRO",
    "LEO",
    "DAI",
    "FDUSD",
    "TUSD",
    "USDC",
    "PAXG",
    # Extra liquid large alts often treated as "real" for swing
    "S",
    "HYPE",
    "WIF",  # optional — remove if strict anti-meme; kept off junk to allow via quality? leave OUT of quality
}


def base_asset(symbol: str) -> str:
    s = symbol.upper()
    if s.endswith("USDT"):
        return s[:-4]
    if s.endswith("USD"):
        return s[:-3]
    return s


def is_structural_junk(symbol: str) -> bool:
    b = base_asset(symbol)
    if any(b.endswith(sfx) for sfx in _JUNK_SUFFIXES):
        return True
    if b in _JUNK_BASES:
        return True
    # 1000/1M meme wrappers
    if b.startswith("1000") or b.startswith("1000000") or b.startswith("1M"):
        return True
    return False


def is_quality_coin(symbol: str, extra: Optional[Set[str]] = None) -> bool:
    b = base_asset(symbol)
    if extra and b in extra:
        return True
    return b in QUALITY_BASES


@dataclass
class CoinGateResult:
    ok: bool
    reasons: List[str]
    quote_vol_24h: float
    age_days: float
    base: str


def trailing_quote_vol_usd(
    bars_5m: Sequence[dict],
    asof_ms: int,
    lookback_ms: int = 24 * 3600 * 1000,
) -> float:
    """Sum quote volume for bars with t in [asof-lookback, asof). Causal."""
    start = asof_ms - lookback_ms
    total = 0.0
    # bars assumed sorted ascending
    for b in bars_5m:
        t = int(b["t"])
        if t >= asof_ms:
            break
        if t < start:
            continue
        total += float(b["c"]) * float(b.get("v") or 0)
    return total


def listing_age_days(bars_5m: Sequence[dict], asof_ms: int) -> float:
    if not bars_5m:
        return 0.0
    t0 = int(bars_5m[0]["t"])
    if asof_ms <= t0:
        return 0.0
    return (asof_ms - t0) / (86400 * 1000)


def evaluate_coin_at_entry(
    symbol: str,
    bars_5m: Sequence[dict],
    entry_ms: int,
    *,
    min_quote_vol_24h: float = 5_000_000.0,
    min_age_days: float = 30.0,
    require_quality_coin: bool = True,
    extra_quality_bases: Optional[Set[str]] = None,
    reject_junk: bool = True,
) -> CoinGateResult:
    """
    Pre-trade gate. Call immediately before opening a DT/DB position.
    """
    reasons: List[str] = []
    base = base_asset(symbol)
    vol = trailing_quote_vol_usd(bars_5m, entry_ms)
    age = listing_age_days(bars_5m, entry_ms)

    if reject_junk and is_structural_junk(symbol):
        reasons.append("junk_or_meme_or_leveraged")

    if vol < min_quote_vol_24h:
        reasons.append(f"low_liquidity_24h:{vol:.0f}<{min_quote_vol_24h:.0f}")

    if age < min_age_days:
        reasons.append(f"too_new:{age:.1f}d<{min_age_days:.0f}d")

    if require_quality_coin and not is_quality_coin(symbol, extra_quality_bases):
        reasons.append("not_quality_market_coin")

    return CoinGateResult(
        ok=len(reasons) == 0,
        reasons=reasons,
        quote_vol_24h=vol,
        age_days=age,
        base=base,
    )
