using Binance.Net.Interfaces.Clients;

namespace CoinSoul.Trading.Core;

public interface ISymbolValidator
{
    Task<bool> ExistsAsync(string symbol, CancellationToken ct);
}

public sealed class BinanceSymbolValidator : ISymbolValidator
{
    private readonly IBinanceRestClient _client;
    private HashSet<string>? _cache;
    private DateTime _cacheAtUtc;

    public BinanceSymbolValidator(IBinanceRestClient client)
    {
        _client = client;
    }

    public async Task<bool> ExistsAsync(string symbol, CancellationToken ct)
    {
        // cache 15 min
        if (_cache is not null && _cacheAtUtc.AddMinutes(15) > DateTime.UtcNow)
            return _cache.Contains(symbol);

        var info = await _client.SpotApi.ExchangeData.GetExchangeInfoAsync(ct: ct);
        if (!info.Success || info.Data is null)
            return false;

        _cache = info.Data.Symbols
            .Select(s => s.Name)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        _cacheAtUtc = DateTime.UtcNow;

        return _cache.Contains(symbol);
    }
}
