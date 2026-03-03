using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Binance.Net.Enums;
using Binance.Net.Interfaces;
using Binance.Net.Interfaces.Clients;
using CoinSoul.BinanceService.API;
using CoinSoul.BinanceService.Services.SpotTradeService;
using CoinSoul.Repository.DbContext;
using CoinSoul.Trading.Application;
using CoinSoul.Trading.Core;
using CoinSoul.Trading.Engine.Cache;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;

namespace CoinSoul.Trading.Engine;

public sealed class OpportunityDetector
{
    private readonly IMarketKlineProvider _klines;
    private readonly ISymbolValidator _validator;
    private readonly IBestSymbolsService _bestSymbols;
    private readonly CoinSoulDbContext _db;
    private readonly ILogger<OpportunityDetector> _logger;
    private readonly IBinanceRestClient _binance;
    private readonly IMarketDataCache _cache;
    private readonly IClock _clock;
    private readonly OpportunityScanOptions _scanOptions;
    
    private DateTime _lastScanUtc = DateTime.MinValue;

    public sealed record Candidate(string Symbol, decimal Score, string Reason);

    public sealed record ScanDiagnostics(
        int TotalScanned,
        int PrefilterPassed,
        int DeepAnalyzed,
        int FinalPassed,
        TimeSpan PrefilterDuration,
        TimeSpan DeepAnalyzeDuration,
        TimeSpan TotalDuration,
        Dictionary<string, int> RejectionCounts);

    public OpportunityDetector(
        IMarketKlineProvider klines,
        ISymbolValidator validator,
        IBestSymbolsService bestSymbols,
        CoinSoulDbContext db,
        ILogger<OpportunityDetector> logger,
        IBinanceRestClient binance,
        IMarketDataCache cache,
        IClock clock,
        IConfiguration configuration)
    {
        _klines = klines;
        _validator = validator;
        _bestSymbols = bestSymbols;
        _db = db;
        _logger = logger;
        _binance = binance;
        _cache = cache;
        _clock = clock;
        
        _scanOptions = new OpportunityScanOptions();
        configuration.GetSection("OpportunityScan").Bind(_scanOptions);
    }

    /// <summary>
    /// Two-stage parallel opportunity scanning:
    /// 1. Fast prefilter using cached 24h tickers (volume + spread filter)
    /// 2. Parallel deep analysis of top candidates (book + klines + scoring)
    /// </summary>
    public async Task<(List<Candidate> Candidates, ScanDiagnostics Diagnostics)> ScanTopAsync(
        BotSettings settings,
        int takeTop = 8,
        int minScanSeconds = 5,
        CancellationToken ct = default)
    {
        var scanStart = _clock.UtcNow;
        
        // ✅ Throttle scanning to prevent spam
        if (_lastScanUtc.AddSeconds(minScanSeconds) > scanStart)
        {
            _logger.LogDebug("[SCAN_THROTTLED] Last scan was {Elapsed:F1}s ago (min={Min}s)",
                (scanStart - _lastScanUtc).TotalSeconds, minScanSeconds);
            return (new List<Candidate>(), CreateEmptyDiagnostics("THROTTLED"));
        }

        _lastScanUtc = scanStart;

        var rejectionCounts = InitializeRejectionCounts();

        // ====================================================================
        // STAGE 1: FAST PREFILTER using cached 24h tickers
        // ====================================================================
        var prefilterStart = _clock.UtcNow;
        
        // ✅ DIAGNOSTIC: Log prefilter start
        _logger.LogInformation("[DETECTOR_PREFILTER_START] Starting prefilter with MaxSpread={Spread}%, " +
            "MinVolume={Volume}, RsiMax={Rsi}, MomMin={Mom}%",
            settings.MaxSpreadPct, settings.MinVolume24hUsd, settings.RsiMaxForEntry, settings.MomentumMinPct);
        
        var prefilterCandidates = await PrefilterSymbolsAsync(settings, rejectionCounts, ct);
        
        var prefilterDuration = _clock.UtcNow - prefilterStart;

        // ✅ DIAGNOSTIC: Log prefilter result
        _logger.LogCritical("[DETECTOR_PREFILTER_COMPLETE] Passed={Count}/{Total} in {Duration}ms | " +
            "Rejected: REGEX={Regex}, VOLUME_LOW={Vol}, VOLATILITY_HIGH={Volat}",
            prefilterCandidates.Count,
            rejectionCounts["TOTAL_SCANNED"],
            prefilterDuration.TotalMilliseconds,
            rejectionCounts["REGEX"],
            rejectionCounts["VOLUME_LOW"],
            rejectionCounts["VOLATILITY_HIGH"]);

        if (prefilterCandidates.Count == 0)
        {
            var scanTotalDuration = _clock.UtcNow - scanStart;
            var diag = new ScanDiagnostics(
                0, 0, 0, 0,
                prefilterDuration, TimeSpan.Zero, scanTotalDuration,
                rejectionCounts);
            
            LogScanSummary(diag, settings);
            return (new List<Candidate>(), diag);
        }

        // ====================================================================
        // STAGE 2: PARALLEL DEEP ANALYSIS with bounded concurrency
        // ====================================================================
        var deepAnalyzeStart = _clock.UtcNow;
        
        // ✅ DIAGNOSTIC: Log deep analyze start
        _logger.LogInformation("[DETECTOR_DEEP_START] Analyzing {Count} symbols with parallelism={Par}, timeout={Timeout}ms",
            prefilterCandidates.Count, _scanOptions.MaxParallelism, _scanOptions.DeepAnalyzeTimeoutMs);
        
        var deepResults = await DeepAnalyzeParallelAsync(
            prefilterCandidates, 
            settings, 
            rejectionCounts, 
            ct);
        
        var deepAnalyzeDuration = _clock.UtcNow - deepAnalyzeStart;

        // ✅ DIAGNOSTIC: Log deep analyze result
        _logger.LogCritical("[DETECTOR_DEEP_COMPLETE] Passed={Count}/{Total} in {Duration}ms | " +
            "Rejected: SPREAD={Spr}, RSI_HIGH={Rsi}, MOM_WEAK={Mom}, NO_BOOK={Book}, NO_KLINES={Kl}",
            deepResults.Count,
            prefilterCandidates.Count,
            deepAnalyzeDuration.TotalMilliseconds,
            rejectionCounts["SPREAD"],
            rejectionCounts["RSI_HIGH"],
            rejectionCounts["MOM_WEAK"],
            rejectionCounts["NO_BOOK"],
            rejectionCounts["NO_KLINES"]);

        // ====================================================================
        // STAGE 3: DETERMINISTIC ORDERING - Sort by Score desc, take top N
        // ====================================================================
        var finalCandidates = deepResults
            .OrderByDescending(c => c.Score)
            .Take(takeTop)
            .ToList();

        var totalDuration = _clock.UtcNow - scanStart;

        var diagnostics = new ScanDiagnostics(
            rejectionCounts["TOTAL_SCANNED"],
            prefilterCandidates.Count,
            deepResults.Count,
            finalCandidates.Count,
            prefilterDuration,
            deepAnalyzeDuration,
            totalDuration,
            rejectionCounts);

        LogScanSummary(diagnostics, settings);

        return (finalCandidates, diagnostics);
    }

    /// <summary>
    /// STAGE 1: Fast prefilter using cached 24h tickers
    /// Filters by: regex, volume, spread estimate
    /// Returns top N candidates for deep analysis
    /// </summary>
    private async Task<List<string>> PrefilterSymbolsAsync(
        BotSettings settings,
        Dictionary<string, int> rejectionCounts,
        CancellationToken ct)
    {
        var effectiveMode = settings.StrategyMode == StrategyMode.AutoScalperD
            ? StrategyAMode.Balanced
            : settings.StrategyAMode;

        // Get all 24h tickers from cache (very fast)
        var tickers = await _cache.GetOrFetch24hTickersAsync(ct);
        
        if (tickers == null || tickers.Count == 0)
        {
            rejectionCounts["NO_TICKERS"] = 1;
            _logger.LogWarning("[DETECTOR_PREFILTER_NO_TICKERS] Cache returned no tickers");
            return new List<string>();
        }

        _logger.LogInformation("[DETECTOR_PREFILTER_TICKERS] Retrieved {Count} tickers from cache",
            tickers.Count);

        var candidates = new List<(string Symbol, decimal Volume, decimal LastPrice)>();

        foreach (var ticker in tickers)
        {
            ct.ThrowIfCancellationRequested();
            
            rejectionCounts["TOTAL_SCANNED"]++;

            // ✅ Regex filter
            if (!System.Text.RegularExpressions.Regex.IsMatch(
                ticker.Symbol, @"^[A-Z0-9]{4,15}USDT$"))
            {
                rejectionCounts["REGEX"]++;
                continue;
            }

            // ✅ Volume filter
            if (ticker.QuoteVolume < settings.MinVolume24hUsd)
            {
                rejectionCounts["VOLUME_LOW"]++;
                continue;
            }

            // ✅ Estimate spread from price change (rough filter)
            // Skip symbols with extreme volatility (likely wide spread)
            var absChange = Math.Abs(ticker.PriceChangePercent);
            if (absChange > 15m) // 15% in 24h = likely too volatile
            {
                rejectionCounts["VOLATILITY_HIGH"]++;
                continue;
            }

            candidates.Add((ticker.Symbol, ticker.QuoteVolume, ticker.LastPrice));
        }

        // ✅ Sort by volume descending, take top N for deep analysis
        var topCandidates = candidates
            .OrderByDescending(c => c.Volume)
            .Take(_scanOptions.PrefilterTake)
            .Select(c => c.Symbol)
            .ToList();

        return topCandidates;
    }

    /// <summary>
    /// STAGE 2: Parallel deep analysis with bounded concurrency
    /// Fetches book ticker + klines for each candidate
    /// Computes RSI, momentum, spread, and score
    /// </summary>
    private async Task<List<Candidate>> DeepAnalyzeParallelAsync(
        List<string> symbols,
        BotSettings settings,
        Dictionary<string, int> rejectionCounts,
        CancellationToken ct)
    {
        var interval = KlineInterval.ThreeMinutes;
        var limit = 160;
        var rsiPeriod = 14;

        var semaphore = new SemaphoreSlim(_scanOptions.MaxParallelism);
        var results = new List<Candidate>();
        var resultsLock = new object();

        var tasks = symbols.Select(async symbol =>
        {
            await semaphore.WaitAsync(ct);
            
            try
            {
                using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                cts.CancelAfter(_scanOptions.DeepAnalyzeTimeoutMs);

                var candidate = await DeepAnalyzeSymbolAsync(
                    symbol, 
                    settings, 
                    interval, 
                    limit, 
                    rsiPeriod, 
                    rejectionCounts, 
                    cts.Token);

                if (candidate != null)
                {
                    lock (resultsLock)
                    {
                        results.Add(candidate);
                    }
                }
            }
            catch (OperationCanceledException)
            {
                lock (rejectionCounts)
                {
                    rejectionCounts["TIMEOUT"]++;
                }
                
                _logger.LogWarning("[DEEP_TIMEOUT] {Symbol} exceeded {Timeout}ms",
                    symbol, _scanOptions.DeepAnalyzeTimeoutMs);
            }
            catch (Exception ex)
            {
                lock (rejectionCounts)
                {
                    rejectionCounts["EXCEPTION"]++;
                }
                
                _logger.LogError(ex, "[DEEP_ERROR] {Symbol}", symbol);
            }
            finally
            {
                semaphore.Release();
            }
        });

        await Task.WhenAll(tasks);

        return results;
    }

    /// <summary>
    /// Deep analyze single symbol: book + klines + scoring
    /// ✅ ENHANCED: Logs each rejection reason
    /// </summary>
    private async Task<Candidate?> DeepAnalyzeSymbolAsync(
        string symbol,
        BotSettings settings,
        KlineInterval interval,
        int limit,
        int rsiPeriod,
        Dictionary<string, int> rejectionCounts,
        CancellationToken ct)
    {
        // ✅ Validator check
        if (!await _validator.ExistsAsync(symbol, ct))
        {
            lock (rejectionCounts) { rejectionCounts["VALIDATOR"]++; }
            _logger.LogDebug("[FILTER_REJECT] {Symbol} - VALIDATOR", symbol);
            return null;
        }

        // ✅ Fetch book ticker from cache
        var bookTicker = await _cache.GetOrFetchBookTickerAsync(symbol, ct);
        if (bookTicker == null)
        {
            lock (rejectionCounts) { rejectionCounts["NO_BOOK"]++; }
            _logger.LogDebug("[FILTER_REJECT] {Symbol} - NO_BOOK", symbol);
            return null;
        }

        if (bookTicker.BidPrice <= 0 || bookTicker.AskPrice <= 0)
        {
            lock (rejectionCounts) { rejectionCounts["BAD_BIDASK"]++; }
            _logger.LogDebug("[FILTER_REJECT] {Symbol} - BAD_BIDASK (Bid={Bid}, Ask={Ask})",
                symbol, bookTicker.BidPrice, bookTicker.AskPrice);
            return null;
        }

        // ✅ Spread check
        var spread = (bookTicker.AskPrice - bookTicker.BidPrice) / bookTicker.BidPrice * 100m;
        if (spread > settings.MaxSpreadPct)
        {
            lock (rejectionCounts) { rejectionCounts["SPREAD"]++; }
            _logger.LogDebug("[FILTER_REJECT] {Symbol} - SPREAD={Spread:F3}% > max={Max}%",
                symbol, spread, settings.MaxSpreadPct);
            return null;
        }

        // ✅ Fetch klines from cache
        var klineData = await _cache.GetOrFetchKlinesAsync(symbol, interval, limit, ct);
        if (klineData == null || klineData.Closes.Count < 50)
        {
            lock (rejectionCounts) { rejectionCounts["NO_KLINES"]++; }
            _logger.LogDebug("[FILTER_REJECT] {Symbol} - NO_KLINES (count={Count})",
                symbol, klineData?.Closes.Count ?? 0);
            return null;
        }

        var closes = klineData.Closes;

        // ✅ Calculate RSI
        var rsi = CalculateRsi(closes, rsiPeriod);
        if (rsi > settings.RsiMaxForEntry)
        {
            lock (rejectionCounts) { rejectionCounts["RSI_HIGH"]++; }
            _logger.LogDebug("[FILTER_REJECT] {Symbol} - RSI={Rsi:F1} > max={Max}",
                symbol, rsi, settings.RsiMaxForEntry);
            return null;
        }

        // ✅ Calculate momentum
        var mom = closes.Count > 5 ? (closes[^1] - closes[^5]) / closes[^5] * 100m : 0m;
        if (mom < settings.MomentumMinPct)
        {
            lock (rejectionCounts) { rejectionCounts["MOM_WEAK"]++; }
            _logger.LogDebug("[FILTER_REJECT] {Symbol} - MOM={Mom:F2}% < min={Min}%",
                symbol, mom, settings.MomentumMinPct);
            return null;
        }

        // ✅ Calculate score
        var score = CalculateScore(rsi, mom, spread);
        if (score <= 0)
        {
            lock (rejectionCounts) { rejectionCounts["SCORE_ZERO"]++; }
            _logger.LogDebug("[FILTER_REJECT] {Symbol} - SCORE_ZERO", symbol);
            return null;
        }

        // ✅ DIAGNOSTIC: Log accepted symbol
        _logger.LogInformation("[FILTER_ACCEPT] {Symbol} - RSI={Rsi:F1}, MOM={Mom:F2}%, SPREAD={Spread:F3}%, SCORE={Score:F1}",
            symbol, rsi, mom, spread, score);

        return new Candidate(
            symbol, 
            score, 
            $"RSI={rsi:F1} MOM={mom:F2}% SPREAD={spread:F3}%");
    }

    public async Task<(bool Ok, string Why)> ConfirmEntryNowAsync(
        string symbol,
        BotSettings settings,
        CancellationToken ct)
    {
        var bookTicker = await _cache.GetOrFetchBookTickerAsync(symbol, ct);
        if (bookTicker == null)
            return (false, "NO_BOOK_TICKER");

        var spread = (bookTicker.AskPrice - bookTicker.BidPrice) / bookTicker.BidPrice * 100m;
        if (spread > settings.MaxSpreadPct)
            return (false, $"SPREAD={spread:F3}% > max={settings.MaxSpreadPct}%");

        var klineData = await _cache.GetOrFetchKlinesAsync(
            symbol, 
            KlineInterval.ThreeMinutes, 
            100, 
            ct);
        
        if (klineData == null || klineData.Closes.Count < 14)
            return (false, "INSUFFICIENT_KLINES");

        var rsi = CalculateRsi(klineData.Closes, 14);

        if (rsi > settings.RsiMaxForEntry)
            return (false, $"RSI={rsi:F1} > max={settings.RsiMaxForEntry}");

        return (true, $"RSI={rsi:F1} OK");
    }

    private void LogScanSummary(
        ScanDiagnostics diag,
        BotSettings settings)
    {
        var topReasons = diag.RejectionCounts
            .Where(kvp => kvp.Value > 0 && kvp.Key != "TOTAL_SCANNED")
            .OrderByDescending(kvp => kvp.Value)
            .Take(5)
            .Select(kvp => $"{kvp.Key}={kvp.Value}")
            .ToList();

        _logger.LogCritical(
            "[DETECTOR_SCAN_COMPLETE] Scanned={Total}, Prefilter={Pre}, DeepAnalyzed={Deep}, Final={Final} | " +
            "PrefilterMs={PreMs:F0}, DeepMs={DeepMs:F0}, TotalMs={TotalMs:F0} | " +
            "TopRejects=[{Reasons}] | MaxSpread={Spread}%, RsiMax={Rsi}, MomMin={Mom}%, MinVol={Vol}, Mode={Mode}",
            diag.TotalScanned,
            diag.PrefilterPassed,
            diag.DeepAnalyzed,
            diag.FinalPassed,
            diag.PrefilterDuration.TotalMilliseconds,
            diag.DeepAnalyzeDuration.TotalMilliseconds,
            diag.TotalDuration.TotalMilliseconds,
            string.Join(", ", topReasons),
            settings.MaxSpreadPct,
            settings.RsiMaxForEntry,
            settings.MomentumMinPct,
            settings.MinVolume24hUsd,
            settings.StrategyMode);
    }

    private Dictionary<string, int> InitializeRejectionCounts()
    {
        return new Dictionary<string, int>
        {
            ["TOTAL_SCANNED"] = 0,
            ["REGEX"] = 0,
            ["VOLUME_LOW"] = 0,
            ["VOLATILITY_HIGH"] = 0,
            ["NO_TICKERS"] = 0,
            ["VALIDATOR"] = 0,
            ["NO_BOOK"] = 0,
            ["BAD_BIDASK"] = 0,
            ["SPREAD"] = 0,
            ["NO_KLINES"] = 0,
            ["RSI_HIGH"] = 0,
            ["MOM_WEAK"] = 0,
            ["SCORE_ZERO"] = 0,
            ["TIMEOUT"] = 0,
            ["EXCEPTION"] = 0
        };
    }

    private ScanDiagnostics CreateEmptyDiagnostics(string reason)
    {
        var counts = InitializeRejectionCounts();
        counts[reason] = 1;
        
        return new ScanDiagnostics(
            0, 0, 0, 0,
            TimeSpan.Zero, TimeSpan.Zero, TimeSpan.Zero,
            counts);
    }

    private decimal CalculateRsi(List<decimal> closes, int period)
    {
        if (closes.Count < period + 1) return 50m;

        var gains = new List<decimal>();
        var losses = new List<decimal>();

        for (int i = 1; i < closes.Count; i++)
        {
            var change = closes[i] - closes[i - 1];
            gains.Add(change > 0 ? change : 0);
            losses.Add(change < 0 ? -change : 0);
        }

        var avgGain = gains.TakeLast(period).Average();
        var avgLoss = losses.TakeLast(period).Average();

        if (avgLoss == 0) return 100m;

        var rs = avgGain / avgLoss;
        return 100m - (100m / (1m + rs));
    }

    private decimal CalculateScore(decimal rsi, decimal mom, decimal spread)
    {
        var rsiScore = (70m - rsi) / 70m * 40m;
        var momScore = mom > 0 ? Math.Min(mom * 3m, 30m) : 0m;
        var spreadScore = spread < 0.10m ? 20m : (0.20m - spread) / 0.10m * 20m;

        return Math.Max(0, rsiScore + momScore + spreadScore);
    }
}

public sealed class OpportunityScanOptions
{
    public int MaxParallelism { get; set; } = 5;
    public int TakeTop { get; set; } = 8;
    public int PrefilterTake { get; set; } = 50;
    public int DeepAnalyzeTimeoutMs { get; set; } = 2000;
}
