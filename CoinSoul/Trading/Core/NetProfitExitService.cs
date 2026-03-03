using CoinSoul.Entities;

namespace CoinSoul.Trading.Core;

/// <summary>
/// Calculates take-profit price from net USD target
/// Accounts for fees, slippage, and spread
/// </summary>
public sealed class NetProfitExitService
{
    /// <summary>
    /// Computes TP price required to achieve net profit target
    /// </summary>
    public static decimal ComputeTpFromNetUsd(
        decimal entryPrice,
        decimal executedQty,
        decimal netProfitTargetUsd,
        BotSettingsEntity settings)
    {
        // Calculate total cost basis
        var entryCost = entryPrice * executedQty;

        // Fee on entry (already paid)
        var entryFee = entryCost * settings.TakerFeeRate;

        // Target exit value (before fees)
        // exitValue = entryCost + netProfit + exitFee + slippage + spread
        // exitFee = exitValue * makerFeeRate (if using limit TP)
        // Solve: exitValue = entryCost + netProfit + (exitValue * makerFeeRate) + buffers

        var slippageBuffer = entryCost * (settings.SlippageBufferPct / 100m);
        var spreadBuffer = entryCost * (settings.SpreadBufferPct / 100m);

        // exitValue * (1 - makerFeeRate) = entryCost + netProfit + slippageBuffer + spreadBuffer
        var requiredGross = entryCost + netProfitTargetUsd + slippageBuffer + spreadBuffer;
        var exitValue = requiredGross / (1m - settings.MakerFeeRate);

        // TP price
        var tpPrice = exitValue / executedQty;

        return tpPrice;
    }

    /// <summary>
    /// Computes stop loss price from percentage
    /// </summary>
    public static decimal ComputeStopPrice(
        decimal entryPrice,
        decimal stopLossPct)
    {
        return entryPrice * (1m - stopLossPct / 100m);
    }

    /// <summary>
    /// Computes stop limit price (below stop price)
    /// </summary>
    public static decimal ComputeStopLimitPrice(
        decimal stopPrice,
        decimal bufferPct)
    {
        return stopPrice * (1m - bufferPct / 100m);
    }

    /// <summary>
    /// Validates OCO price relationships
    /// </summary>
    public static (bool Valid, string Reason) ValidateOcoPrices(
        decimal entryPrice,
        decimal tpPrice,
        decimal stopPrice,
        decimal stopLimitPrice)
    {
        if (tpPrice <= entryPrice)
            return (false, $"TP {tpPrice} <= Entry {entryPrice}");

        if (stopPrice >= entryPrice)
            return (false, $"Stop {stopPrice} >= Entry {entryPrice}");

        if (stopLimitPrice >= stopPrice)
            return (false, $"StopLimit {stopLimitPrice} >= Stop {stopPrice}");

        return (true, "");
    }
}