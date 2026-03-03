using CoinSoul.Entities;
using CoinSoul.Repository.DbContext;
using CoinSoul.Trading.Core;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace CoinSoul.Trading.Engine;

public sealed class PrecisionTradeExecutor
{
    private readonly CoinSoulDbContext _db;
    private readonly ITradeExecutor _exec;
    private readonly NetProfitTargetService _netProfit;
    private readonly ExecutionGuardService _guard;
    private readonly IAccountTradeWriter _tradeWriter;
    private readonly HybridEntryService _hybridEntry;
    private readonly ExecutionLockService _executionLock;
    private readonly ILogger<PrecisionTradeExecutor> _logger; // ✅ NEW
    private readonly PortfolioRefreshService _portfolioRefresh; // ✅ NEW

    public PrecisionTradeExecutor(
        CoinSoulDbContext db,
        ITradeExecutor exec,
        NetProfitTargetService netProfit,
        ExecutionGuardService guard,
        IAccountTradeWriter tradeWriter,
        HybridEntryService hybridEntry,
        ExecutionLockService executionLock,
        ILogger<PrecisionTradeExecutor> logger, // ✅ NEW
        PortfolioRefreshService portfolioRefresh) // ✅ NEW
    {
        _db = db;
        _exec = exec;
        _netProfit = netProfit;
        _guard = guard;
        _tradeWriter = tradeWriter;
        _hybridEntry = hybridEntry;
        _executionLock = executionLock;
        _logger = logger;
        _portfolioRefresh = portfolioRefresh; // ✅ NEW
    }

    public async Task<ExecuteTradeResult> ExecutePrecisionTradeAsync(
        string symbol,
        decimal tradeSizeUsd,
        BotSettingsEntity settings,
        MarketRegimeDecision regimeDecision,
        Action<string, string>? log,
        CancellationToken ct)
    {
        // Before executing trade:
        await using var lockLease = await _executionLock.TryAcquireEntryLockAsync(
            symbol, 
            TimeSpan.FromSeconds(30), 
            "PrecisionExecutor", 
            ct);

        if (!lockLease.Acquired)
        {
            return new ExecuteTradeResult
            {
                Success = false,
                Error = "[LOCK_BUSY] Entry lock held for " + symbol
            };
        }

        try
        {
            var pos = new PositionEntity
            {
                Symbol = symbol,
                Stage = (int)TradeStage.EntryPending,
                IsActive = true,
                IsOpen = true,
                TargetNetProfitUsd = settings.NetProfitTargetUsd,
                OpenedAtUtc = DateTime.UtcNow
            };

            _db.Positions.Add(pos);
            await _db.SaveChangesAsync(ct);

            await LogStageEventAsync(pos.Id, symbol, "ENTRY_PENDING", "Created position", ct);

            // ✅ FIXED: Now returns LiveBuyResult
            var buy = await _hybridEntry.ExecuteHybridEntryAsync(symbol, tradeSizeUsd, settings, ct);

            if (!buy.Success || buy.ExecutedQty <= 0)
            {
                pos.Stage = (int)TradeStage.Failed;
                pos.IsActive = false;
                pos.LastError = buy.Error;
                await _db.SaveChangesAsync(ct);
                await LogStageEventAsync(pos.Id, symbol, "ENTRY_FAILED", buy.Error ?? "Unknown", ct);
                
                return new ExecuteTradeResult { Success = false, Error = buy.Error, PositionId = pos.Id };
            }

            pos.Stage = (int)TradeStage.EntryFilled;
            pos.BuyOrderId = buy.OrderId;
            pos.EntryPrice = buy.AvgPrice;
            pos.Quantity = buy.ExecutedQty;
            pos.QuoteUsedUsdt = buy.QuoteUsed;
            pos.FeesPaidUsd = buy.QuoteUsed * settings.TakerFeeRate;
            await _db.SaveChangesAsync(ct);

            await LogStageEventAsync(pos.Id, symbol, "ENTRY_FILLED", $"Bought {buy.ExecutedQty:0.########} @ {buy.AvgPrice:0.########}", ct);

            // ✅ NEW: Save to AccountTrades table
            await SaveBuyTradeToAccountTradesAsync(symbol, buy, ct);

            // ✅ CRITICAL: BALANCE REFRESH AFTER ENTRY
            await Task.Delay(settings.BalanceRefreshCooldownMs, ct); // Wait for Binance to update
            var portfolioSnapshot = await _portfolioRefresh.RefreshAsync(settings, forceRefresh: true, ct);

            _logger.LogInformation("[BALANCE_REFRESH] After entry: Free=${Free:N2} Locked=${Locked:N2}",
                portfolioSnapshot.FreeUsdt, portfolioSnapshot.LockedUsdt);

            log?.Invoke("INFO", $"[BALANCE_REFRESH] Free=${portfolioSnapshot.FreeUsdt:N2} Locked=${portfolioSnapshot.LockedUsdt:N2}");

            // ✅ CAPITAL GUARD: Check if can continue trading
            var minRequired = settings.MinUsdtToOpenNewPosition + settings.MinFreeUsdtReserve;
            if (portfolioSnapshot.FreeUsdt < minRequired)
            {
                _logger.LogWarning("[CAPITAL_DEPLETED] Free=${Free:N2} < Required=${Required:N2}",
                    portfolioSnapshot.FreeUsdt, minRequired);

                await LogTradingEventAsync("CAPITAL_BLOCK", symbol,
                    $"Capital depleted after entry: Free=${portfolioSnapshot.FreeUsdt:N2} < Required=${minRequired:N2}",
                    pos.Id, ct);
            }

            // Continue with OCO placement...
            var rules = await _exec.GetRulesAsync(symbol, ct);
            if (rules == null)
            {
                pos.LastError = "Rules unavailable";
                await _db.SaveChangesAsync(ct);
                return new ExecuteTradeResult { Success = false, Error = "Rules unavailable", PositionId = pos.Id };
            }

            // Calculate TP/SL prices
            var baseNetTarget = settings.NetProfitTargetUsd;
            var effectiveNetTarget = baseNetTarget * regimeDecision.TpMultiplier;

            var tpPrice = NetProfitExitService.ComputeTpFromNetUsd(
                pos.EntryPrice,
                pos.Quantity,
                effectiveNetTarget,
                settings);

            var stopPriceRaw = NetProfitExitService.ComputeStopPrice(pos.EntryPrice, settings.StopLossGrossPct);
            var stopLimitPriceRaw = NetProfitExitService.ComputeStopLimitPrice(stopPriceRaw, settings.OcoStopLimitBufferPct);

            // Quantize quantity
            var qtyResult = SymbolRulesNormalizer.NormalizeQty(pos.Quantity, rules.StepSize, rules.MinQty);
            if (!qtyResult.Ok)
            {
                pos.LastError = qtyResult.Why;
                await _db.SaveChangesAsync(ct);
                return new ExecuteTradeResult { Success = false, Error = qtyResult.Why, PositionId = pos.Id };
            }

            var normQty = qtyResult.NormalizedQty;

            // ✅ NEW: Place OCO with retry logic
            pos.Stage = (int)TradeStage.OcoPlacing;
            await _db.SaveChangesAsync(ct);

            var ocoResult = await PlaceOcoWithRetryAsync(
                pos,
                symbol,
                normQty,
                tpPrice,
                stopPriceRaw,
                stopLimitPriceRaw,
                rules,
                settings,
                log,
                ct);

            if (ocoResult.Success)
            {
                pos.Stage = (int)TradeStage.OcoPlaced;
                pos.OcoOrderId = ocoResult.OrderListId;
                await _db.SaveChangesAsync(ct);

                await LogStageEventAsync(pos.Id, symbol, "OCO_OK", $"ListId={ocoResult.OrderListId}", ct);
                return new ExecuteTradeResult { Success = true, PositionId = pos.Id };
            }
            else
            {
                log?.Invoke("WARN", $"[OCO_FAIL_ALL_RETRIES] {symbol}: {ocoResult.Error}");
                
                // Fallback to separate orders
                if (settings.PlaceSeparateTpSlIfOcoFails)
                {
                    await PlaceFallbackOrdersAsync(pos, normQty, tpPrice, stopPriceRaw, rules, settings, ct);
                    return new ExecuteTradeResult { Success = true, PositionId = pos.Id };
                }
                else
                {
                    pos.CloseReason = "OCO_FAIL_NO_FALLBACK";
                    pos.Stage = (int)TradeStage.OcoPlaced;
                    await _db.SaveChangesAsync(ct);
                    await LogStageEventAsync(pos.Id, symbol, "OCO_FAIL_NO_FALLBACK", "Fallback disabled", ct);
                    return new ExecuteTradeResult { Success = true, PositionId = pos.Id };
                }
            }
        }
        finally
        {
            // ✅ ALWAYS RELEASE LOCK
            await lockLease.DisposeAsync();
        }
    }

    /// <summary>
    /// Places OCO with intelligent retry logic
    /// </summary>
    private async Task<OcoRetryResult> PlaceOcoWithRetryAsync(
        PositionEntity pos,
        string symbol,
        decimal quantity,
        decimal tpPrice,
        decimal stopPrice,
        decimal stopLimitPrice,
        SymbolTradingRules rules,
        BotSettingsEntity settings,
        Action<string, string>? log,
        CancellationToken ct)
    {
        // ✅ IDEMPOTENCY: Check if OCO already exists
        if (pos.OcoOrderId.HasValue)
        {
            _logger.LogWarning("[OCO_IDEMPOTENCY] {Symbol} - OCO already placed: {OrderId}", symbol, pos.OcoOrderId);
            return new OcoRetryResult 
            { 
                Success = true, 
                OrderListId = pos.OcoOrderId.Value,
                Error = null 
            };
        }

        var maxAttempts = Math.Max(1, settings.OcoRetryAttempts);
        
        for (int attempt = 1; attempt <= maxAttempts; attempt++)
        {
            try
            {
                // Re-quantize on each attempt
                var normQty = QuantizationService.RoundQtyToStep(quantity, rules.StepSize);
                var normTpPrice = QuantizationService.RoundPriceToTick(tpPrice, rules.TickSize);
                var normStopPrice = QuantizationService.RoundPriceToTick(stopPrice, rules.TickSize);
                
                // ✅ ADAPTIVE BUFFER: Adjust stopLimit on retries
                var bufferAdjustment = 1m - (attempt * 0.0005m); // 0.05% per attempt
                var adjustedStopLimit = stopLimitPrice * bufferAdjustment;
                var normStopLimitPrice = QuantizationService.RoundPriceToTick(adjustedStopLimit, rules.TickSize);

                // ✅ SAFETY: Ensure stopLimit < stop
                if (normStopLimitPrice >= normStopPrice)
                {
                    normStopLimitPrice = normStopPrice - (rules.TickSize * 2);
                }

                // ✅ SAFETY: Ensure TP > entry
                if (normTpPrice <= pos.EntryPrice)
                {
                    normTpPrice = pos.EntryPrice + (rules.TickSize * 3);
                }

                // ✅ SAFETY: Ensure stop < entry
                if (normStopPrice >= pos.EntryPrice)
                {
                    normStopPrice = pos.EntryPrice - (rules.TickSize * 3);
                }

                // ✅ Validate MinNotional
                var notionalCheck = QuantizationService.ValidateMinNotional(normTpPrice, normQty, rules.MinNotional);
                if (!notionalCheck.Valid)
                {
                    _logger.LogWarning("[OCO_NOTIONAL_FAIL] {Symbol} attempt {Attempt}: {Reason}", 
                        symbol, attempt, notionalCheck.Reason);
                    
                    await LogTradingEventAsync("OCO_RETRY", symbol, 
                        $"Attempt {attempt}/{maxAttempts}: {notionalCheck.Reason}", pos.Id, ct);
                    
                    continue; // Skip to next attempt
                }

                // ✅ Validate price relationships
                var validation = NetProfitExitService.ValidateOcoPrices(
                    pos.EntryPrice,
                    normTpPrice,
                    normStopPrice,
                    normStopLimitPrice);

                if (!validation.Valid)
                {
                    _logger.LogWarning("[OCO_VALIDATION_FAIL] {Symbol} attempt {Attempt}: {Reason}", 
                        symbol, attempt, validation.Reason);
                    
                    await LogTradingEventAsync("OCO_RETRY", symbol, 
                        $"Attempt {attempt}/{maxAttempts}: {validation.Reason}", pos.Id, ct);
                    
                    continue;
                }

                // ✅ PLACE OCO
                _logger.LogInformation("[OCO_ATTEMPT] {Symbol} attempt {Attempt}/{MaxAttempts} TP={TP} Stop={Stop} StopLimit={StopLimit}",
                    symbol, attempt, maxAttempts, normTpPrice, normStopPrice, normStopLimitPrice);

                var ocoResult = await _exec.PlaceOcoSellAsync(
                    symbol,
                    normQty,
                    normTpPrice,
                    normStopPrice,
                    normStopLimitPrice,
                    ct);

                if (ocoResult.Success)
                {
                    _logger.LogInformation("[OCO_SUCCESS] {Symbol} on attempt {Attempt}: OrderListId={OrderListId}",
                        symbol, attempt, ocoResult.OrderListId);

                    await LogTradingEventAsync("OCO_OK", symbol, 
                        $"Placed on attempt {attempt}: OrderListId={ocoResult.OrderListId}", pos.Id, ct);

                    return new OcoRetryResult 
                    { 
                        Success = true, 
                        OrderListId = ocoResult.OrderListId,
                        Error = null 
                    };
                }
                else
                {
                    _logger.LogWarning("[OCO_RETRY] {Symbol} attempt {Attempt}/{MaxAttempts} failed: {Error}",
                        symbol, attempt, maxAttempts, ocoResult.Error);

                    await LogTradingEventAsync("OCO_RETRY", symbol, 
                        $"Attempt {attempt}/{maxAttempts} failed: {ocoResult.Error}", pos.Id, ct);

                    // If last attempt, don't sleep
                    if (attempt < maxAttempts)
                    {
                        await Task.Delay(500 * attempt, ct); // Progressive backoff
                    }
                }
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "[OCO_EXCEPTION] {Symbol} attempt {Attempt}: {Message}", 
                    symbol, attempt, ex.Message);

                await LogTradingEventAsync("OCO_RETRY", symbol, 
                    $"Attempt {attempt}/{maxAttempts} exception: {ex.Message}", pos.Id, ct);

                if (attempt >= maxAttempts)
                {
                    return new OcoRetryResult 
                    { 
                        Success = false, 
                        OrderListId = null,
                        Error = $"All {maxAttempts} attempts failed: {ex.Message}" 
                    };
                }
            }
        }

        // All attempts failed
        _logger.LogError("[OCO_FAIL] {Symbol} - all {MaxAttempts} attempts exhausted", symbol, maxAttempts);

        await LogTradingEventAsync("OCO_FAIL", symbol, 
            $"All {maxAttempts} retry attempts failed", pos.Id, ct);

        return new OcoRetryResult 
        { 
            Success = false, 
            OrderListId = null,
            Error = $"OCO failed after {maxAttempts} attempts" 
        };
    }

    /// <summary>
    /// Places separate TP and SL orders as fallback
    /// </summary>
    private async Task PlaceFallbackOrdersAsync(
        PositionEntity pos,
        decimal qty,
        decimal tpPrice,
        decimal stopPrice,
        SymbolTradingRules rules,
        BotSettingsEntity settings,
        CancellationToken ct)
    {
        _logger.LogWarning("[OCO_FALLBACK] {Symbol} - placing separate TP/SL orders", pos.Symbol);

        var normTpPrice = QuantizationService.RoundPriceToTick(tpPrice, rules.TickSize);
        var normStopPrice = QuantizationService.RoundPriceToTick(stopPrice, rules.TickSize);
        var normStopLimitPrice = QuantizationService.RoundPriceToTick(normStopPrice * 0.995m, rules.TickSize);

        // Place TP order
        var tpResult = await _exec.PlaceLimitSellAsync(pos.Symbol, qty, normTpPrice, ct);
        if (tpResult.Success && tpResult.OrderId.HasValue)
        {
            pos.TakeProfitOrderId = tpResult.OrderId.Value;
            await LogStageEventAsync(pos.Id, pos.Symbol, "FALLBACK_TP_OK", $"OrderId={tpResult.OrderId}", ct);
        }

        // Place SL order
        var slResult = await _exec.PlaceStopLossLimitAsync(pos.Symbol, qty, normStopPrice, normStopLimitPrice, ct);
        if (slResult.Success && slResult.OrderId.HasValue)
        {
            pos.StopLossOrderId = slResult.OrderId.Value;
            await LogStageEventAsync(pos.Id, pos.Symbol, "FALLBACK_SL_OK", $"OrderId={slResult.OrderId}", ct);
        }

        pos.CloseReason = "OCO_FALLBACK";
        pos.Stage = (int)TradeStage.OcoPlaced;
        await _db.SaveChangesAsync(ct);

        await LogTradingEventAsync("OCO_FALLBACK", pos.Symbol, 
            "Using separate TP/SL orders after OCO failure", pos.Id, ct);
    }

    private async Task SaveBuyTradeToAccountTradesAsync(
        string symbol,
        LiveBuyResult buyResult,
        CancellationToken ct)
    {
        try
        {
            var tradeId = GenerateTradeId(buyResult.OrderId ?? 0, DateTime.UtcNow);

            var accountTrade = new AccountTradeEntity
            {
                TradeId = tradeId,
                Symbol = symbol,
                Side = "BUY",
                Price = buyResult.AvgPrice,
                Quantity = buyResult.ExecutedQty,
                QuoteQty = buyResult.QuoteUsed,
                Commission = 0m,
                CommissionAsset = "UNKNOWN",
                IsMaker = false,
                TradeTimeUtc = DateTime.UtcNow,
                Source = "BOT",
                OrderId = buyResult.OrderId
            };

            await _tradeWriter.SaveAsync(accountTrade, ct);
        }
        catch (Exception ex)
        {
            await LogStageEventAsync(0, symbol, "ACCOUNT_TRADE_SAVE_ERROR", 
                $"Failed to save BUY trade: {ex.Message}", ct);
        }
    }

    private static long GenerateTradeId(long orderId, DateTime timestamp)
    {
        var timestampPart = (timestamp.Ticks / 10000000) & 0x7FF;
        return (orderId << 11) | timestampPart;
    }

    private async Task LogStageEventAsync(int positionId, string symbol, string type, string message, CancellationToken ct)
    {
        _db.Events.Add(new EventEntity
        {
            Level = "INFO",
            Type = type,
            Message = message,
            PositionId = positionId,
            Symbol = symbol,
            AtUtc = DateTime.UtcNow
        });

        await _db.SaveChangesAsync(ct);
    }

    private async Task LogTradingEventAsync(string type, string symbol, string message, int? positionId, CancellationToken ct)
    {
        try
        {
            _db.TradingEvents.Add(new TradingEventEntity
            {
                AtUtc = DateTimeOffset.UtcNow,
                Level = type == "OCO_FAIL" ? "ERROR" : type == "OCO_RETRY" ? "WARN" : "INFO",
                Type = type,
                Symbol = symbol,
                Message = message,
                CorrelationId = positionId?.ToString()
            });

            await _db.SaveChangesAsync(ct);
        }
        catch { }
    }
}

/// <summary>
/// Result from OCO retry attempts
/// </summary>
public sealed record OcoRetryResult
{
    public bool Success { get; init; }
    public long? OrderListId { get; init; }
    public string? Error { get; init; }
}

public sealed class ExecuteTradeResult
{
    public bool Success { get; set; }
    public string? Error { get; set; }
    public int PositionId { get; set; }
}