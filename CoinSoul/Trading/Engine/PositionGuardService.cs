using CoinSoul.Entities;
using CoinSoul.Repository.DbContext;
using Microsoft.EntityFrameworkCore;

namespace CoinSoul.Trading.Engine;

public sealed class PositionGuardService
{
    private readonly CoinSoulDbContext _db;

    public PositionGuardService(CoinSoulDbContext db)
    {
        _db = db;
    }

    /// <summary>
    /// Checks if a new position can be opened for the given symbol
    /// </summary>
    public async Task<CanOpenPositionResult> CanOpenNewPositionAsync(string symbol, CancellationToken ct)
    {
        var settings = await _db.BotSettings.AsNoTracking().FirstAsync(ct);

        var activePositions = await _db.Positions
            .Where(p => p.IsActive)
            .ToListAsync(ct);

        var activeCount = activePositions.Count;
        var maxPositions = settings.MaxConcurrentPositions;

        if (maxPositions > 0 && activeCount >= maxPositions)
        {
            return new CanOpenPositionResult
            {
                CanOpen = false,
                Reason = $"Max positions reached: {activeCount}/{maxPositions}",
                BlockReason = "MAX_POSITIONS"
            };
        }

        if (settings.BlockSameSymbolReentry)
        {
            var hasActiveSymbol = activePositions.Any(p => p.Symbol.Equals(symbol, StringComparison.OrdinalIgnoreCase));
            
            if (hasActiveSymbol)
            {
                return new CanOpenPositionResult
                {
                    CanOpen = false,
                    Reason = $"Symbol {symbol} already has active position",
                    BlockReason = "SAME_SYMBOL"
                };
            }
        }

        return new CanOpenPositionResult
        {
            CanOpen = true,
            Reason = "OK",
            BlockReason = null
        };
    }
}

public sealed class CanOpenPositionResult
{
    public bool CanOpen { get; set; }
    public string Reason { get; set; } = "";
    public string? BlockReason { get; set; }
}