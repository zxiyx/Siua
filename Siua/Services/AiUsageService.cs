using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;

namespace Siua.Services;

/// <summary>单次 AI 请求的用量记录。</summary>
public sealed record AiUsageCallRecord(
    DateTimeOffset Timestamp,
    int PromptTokens,
    int CompletionTokens,
    int TotalTokens,
    long ElapsedMs,
    bool IsSuccess);

/// <summary>按自然日聚合的 AI 用量统计。</summary>
public sealed class DailyAiUsage
{
    public string Date { get; set; } = string.Empty;
    public long PromptTokens { get; set; }
    public long CompletionTokens { get; set; }
    public long TotalTokens { get; set; }
    public int RequestCount { get; set; }
    public int SuccessCount { get; set; }
    public int FailureCount { get; set; }
    public long TotalElapsedMs { get; set; }
}

/// <summary>时间窗口内的 AI 用量汇总与趋势序列。</summary>
public sealed record AiUsageWindowSummary(
    int Days,
    string DateRangeLabel,
    IReadOnlyList<DailyAiUsage> CurrentSeries,
    IReadOnlyList<DailyAiUsage> PreviousSeries,
    long TotalTokens,
    long PromptTokens,
    long CompletionTokens,
    long TodayTokens,
    int TotalRequests,
    int TodayRequests,
    int SuccessCount,
    double SuccessRatePercent,
    double AvgTokensPerCall,
    double AvgLatencyMs,
    double? TokensDeltaPercent,
    double? RequestsDeltaPercent,
    double? LatencyDeltaPercent);

/// <summary>持久化记录本地 AI 调用 Token、请求次数、成功率与响应耗时。</summary>
public sealed class AiUsageService
{
    private const string UsageFileName = "ai-usage.json";
    private const int RetentionDays = 90;
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true
    };

    private readonly object _lock = new();
    private readonly string? _storageFilePath;
    private readonly Dictionary<string, DailyAiUsage> _dailyByDate = new(StringComparer.Ordinal);

    public event Action? UsageChanged;

    public AiUsageService(string? storageDirectory = null)
    {
        if (!string.IsNullOrWhiteSpace(storageDirectory))
        {
            string fullDir = Path.GetFullPath(storageDirectory);
            Directory.CreateDirectory(fullDir);
            _storageFilePath = Path.Combine(fullDir, UsageFileName);
            LoadLocked();
        }
    }

    public void RecordCall(AiUsageCallRecord record)
    {
        ArgumentNullException.ThrowIfNull(record);

        string dateKey = DateOnly.FromDateTime(record.Timestamp.LocalDateTime)
            .ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

        int prompt = Math.Max(0, record.PromptTokens);
        int completion = Math.Max(0, record.CompletionTokens);
        int total = Math.Max(0, record.TotalTokens);
        if (total == 0 && (prompt > 0 || completion > 0))
            total = prompt + completion;
        long elapsed = Math.Max(0, record.ElapsedMs);

        lock (_lock)
        {
            if (!_dailyByDate.TryGetValue(dateKey, out DailyAiUsage? entry))
            {
                entry = new DailyAiUsage { Date = dateKey };
                _dailyByDate[dateKey] = entry;
            }

            entry.PromptTokens += prompt;
            entry.CompletionTokens += completion;
            entry.TotalTokens += total;
            entry.RequestCount += 1;
            if (record.IsSuccess)
                entry.SuccessCount += 1;
            else
                entry.FailureCount += 1;
            entry.TotalElapsedMs += elapsed;

            PruneOldEntriesLocked(DateOnly.FromDateTime(record.Timestamp.LocalDateTime));
            SaveLocked();
        }

        UsageChanged?.Invoke();
    }

    public void Clear()
    {
        lock (_lock)
        {
            _dailyByDate.Clear();
            SaveLocked();
        }

        UsageChanged?.Invoke();
    }

    public AiUsageWindowSummary GetWindowSummary(int days = 14, DateOnly? anchorDate = null)
    {
        int clampedDays = days switch
        {
            <= 7 => 7,
            <= 14 => 14,
            _ => 30
        };

        DateOnly end = anchorDate ?? DateOnly.FromDateTime(DateTime.Now);
        DateOnly start = end.AddDays(-(clampedDays - 1));
        DateOnly prevEnd = start.AddDays(-1);
        DateOnly prevStart = prevEnd.AddDays(-(clampedDays - 1));

        var currentSeries = new List<DailyAiUsage>(clampedDays);
        var previousSeries = new List<DailyAiUsage>(clampedDays);

        lock (_lock)
        {
            for (int i = 0; i < clampedDays; i++)
            {
                DateOnly d = start.AddDays(i);
                currentSeries.Add(CloneOrEmpty(d));

                DateOnly pd = prevStart.AddDays(i);
                previousSeries.Add(CloneOrEmpty(pd));
            }
        }

        long totalTokens = currentSeries.Sum(x => x.TotalTokens);
        long promptTokens = currentSeries.Sum(x => x.PromptTokens);
        long completionTokens = currentSeries.Sum(x => x.CompletionTokens);
        int totalRequests = currentSeries.Sum(x => x.RequestCount);
        int successCount = currentSeries.Sum(x => x.SuccessCount);
        long totalElapsed = currentSeries.Sum(x => x.TotalElapsedMs);

        DailyAiUsage todayEntry = currentSeries[^1];
        double successRate = totalRequests > 0 ? successCount * 100.0 / totalRequests : 0.0;
        double avgTokensPerCall = totalRequests > 0 ? totalTokens / (double)totalRequests : 0.0;
        double avgLatencyMs = totalRequests > 0 ? totalElapsed / (double)totalRequests : 0.0;

        long prevTotalTokens = previousSeries.Sum(x => x.TotalTokens);
        int prevTotalRequests = previousSeries.Sum(x => x.RequestCount);
        long prevTotalElapsed = previousSeries.Sum(x => x.TotalElapsedMs);
        double prevAvgLatency = prevTotalRequests > 0 ? prevTotalElapsed / (double)prevTotalRequests : 0.0;

        string rangeLabel = $"{start.Month}/{start.Day} – {end.Month}/{end.Day}";

        return new AiUsageWindowSummary(
            clampedDays,
            rangeLabel,
            currentSeries,
            previousSeries,
            totalTokens,
            promptTokens,
            completionTokens,
            todayEntry.TotalTokens,
            totalRequests,
            todayEntry.RequestCount,
            successCount,
            successRate,
            avgTokensPerCall,
            avgLatencyMs,
            ComputeDeltaPercent(totalTokens, prevTotalTokens),
            ComputeDeltaPercent(totalRequests, prevTotalRequests),
            ComputeDeltaPercent(avgLatencyMs, prevAvgLatency));
    }

    public static string FormatCompactNumber(double value)
    {
        if (value <= 0)
            return "0";
        if (value >= 1_000_000)
            return $"{value / 1_000_000:0.##}M";
        if (value >= 1_000)
            return $"{value / 1_000:0.#}k";
        return Math.Round(value).ToString("0", CultureInfo.InvariantCulture);
    }

    public static string FormatLatency(double elapsedMs)
    {
        if (elapsedMs <= 0)
            return "0 ms";
        if (elapsedMs >= 1000)
            return $"{elapsedMs / 1000.0:0.00} s";
        return $"{Math.Round(elapsedMs):0} ms";
    }

    private DailyAiUsage CloneOrEmpty(DateOnly date)
    {
        string key = date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        if (_dailyByDate.TryGetValue(key, out DailyAiUsage? existing))
        {
            return new DailyAiUsage
            {
                Date = existing.Date,
                PromptTokens = existing.PromptTokens,
                CompletionTokens = existing.CompletionTokens,
                TotalTokens = existing.TotalTokens,
                RequestCount = existing.RequestCount,
                SuccessCount = existing.SuccessCount,
                FailureCount = existing.FailureCount,
                TotalElapsedMs = existing.TotalElapsedMs
            };
        }

        return new DailyAiUsage { Date = key };
    }

    private static double? ComputeDeltaPercent(double current, double previous)
    {
        if (previous <= 0)
            return null;
        return Math.Round((current - previous) * 100.0 / previous, 1);
    }

    private void PruneOldEntriesLocked(DateOnly anchor)
    {
        DateOnly cutoff = anchor.AddDays(-(RetentionDays - 1));
        string cutoffKey = cutoff.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

        List<string>? toRemove = null;
        foreach (string key in _dailyByDate.Keys)
        {
            if (string.CompareOrdinal(key, cutoffKey) < 0)
                (toRemove ??= []).Add(key);
        }

        if (toRemove is not null)
        {
            foreach (string key in toRemove)
                _dailyByDate.Remove(key);
        }
    }

    private void LoadLocked()
    {
        if (_storageFilePath is null || !File.Exists(_storageFilePath))
            return;

        try
        {
            string json = File.ReadAllText(_storageFilePath, Encoding.UTF8);
            List<DailyAiUsage>? items = JsonSerializer.Deserialize<List<DailyAiUsage>>(json, JsonOptions);
            if (items is null)
                return;

            _dailyByDate.Clear();
            foreach (DailyAiUsage item in items)
            {
                if (!string.IsNullOrWhiteSpace(item.Date) &&
                    DateOnly.TryParseExact(item.Date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out _))
                {
                    _dailyByDate[item.Date] = item;
                }
            }
        }
        catch (Exception)
        {
            // Ignore malformed usage cache and start clean without breaking startup.
            _dailyByDate.Clear();
        }
    }

    private void SaveLocked()
    {
        if (_storageFilePath is null)
            return;

        string tempPath = _storageFilePath + ".tmp";
        try
        {
            List<DailyAiUsage> ordered = _dailyByDate.Values
                .OrderBy(x => x.Date, StringComparer.Ordinal)
                .ToList();
            string json = JsonSerializer.Serialize(ordered, JsonOptions);
            File.WriteAllText(tempPath, json, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
            File.Move(tempPath, _storageFilePath, overwrite: true);
        }
        catch (Exception)
        {
            // Ignore disk write issues so AI answering never fails because of telemetry persistence.
        }
        finally
        {
            try
            {
                if (File.Exists(tempPath))
                    File.Delete(tempPath);
            }
            catch (Exception)
            {
                // Ignore temp cleanup failures.
            }
        }
    }
}
