using System;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Reflection;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace Siua.Services;

/// <summary>描述 GitHub Releases 检查到的可用更新信息。</summary>
public sealed record AppUpdateInfo(
    string CurrentVersion,
    string LatestVersion,
    string ReleaseUrl,
    string? ReleaseTitle,
    string? ReleaseSummary,
    string? ReleaseNotesMarkdown = null);

/// <summary>表示手动或自动检查更新的结果状态。</summary>
public enum UpdateCheckStatus
{
    UpdateAvailable,
    UpToDate,
    Unavailable
}

/// <summary>封装检查更新的状态与可用版本信息。</summary>
public sealed record UpdateCheckResult(UpdateCheckStatus Status, AppUpdateInfo? UpdateInfo);

/// <summary>在应用启动时检查 GitHub Releases 最新版本的轻量服务。</summary>
public sealed partial class UpdateCheckService : IDisposable
{
    public const string LatestReleaseApiUrl = "https://api.github.com/repos/zxiyx/Siua/releases/latest";
    public const string LatestReleaseFallbackUrl = "https://github.com/zxiyx/Siua/releases/latest";
    private static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(6);

    private readonly HttpClient _httpClient;
    private readonly string _currentVersion;
    private bool _disposed;

    public UpdateCheckService(HttpMessageHandler? handler = null, string? currentVersion = null)
    {
        _currentVersion = ResolveCurrentVersion(currentVersion);
        _httpClient = handler is null
            ? new HttpClient()
            : new HttpClient(handler, disposeHandler: false);
        _httpClient.Timeout = RequestTimeout;
        _httpClient.DefaultRequestHeaders.UserAgent.Clear();
        _httpClient.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("Siua", _currentVersion));
        _httpClient.DefaultRequestHeaders.Accept.Clear();
        _httpClient.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));
    }

    public string CurrentVersion => _currentVersion;

    public AppUpdateInfo? LatestAvailableUpdate { get; private set; }

    public event Action<AppUpdateInfo>? UpdateAvailable;
    public event Action<AppUpdateInfo?>? LatestAvailableUpdateChanged;

    public void RecordAvailableUpdate(AppUpdateInfo? updateInfo)
    {
        LatestAvailableUpdate = updateInfo;
        LatestAvailableUpdateChanged?.Invoke(updateInfo);
    }

    public void NotifyUpdateAvailable(AppUpdateInfo updateInfo)
    {
        ArgumentNullException.ThrowIfNull(updateInfo);
        RecordAvailableUpdate(updateInfo);
        UpdateAvailable?.Invoke(updateInfo);
    }

    /// <summary>请求 GitHub Releases 最新版本并返回详细检查结果。</summary>
    public async Task<UpdateCheckResult> CheckForUpdateWithStatusAsync(CancellationToken cancellationToken = default)
    {
        if (_disposed)
            return new UpdateCheckResult(UpdateCheckStatus.Unavailable, null);

        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, LatestReleaseApiUrl);
            using var response = await _httpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken)
                .ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                RecordAvailableUpdate(null);
                return new UpdateCheckResult(UpdateCheckStatus.Unavailable, null);
            }

            await using Stream stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
            using JsonDocument doc = await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken)
                .ConfigureAwait(false);

            JsonElement root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                RecordAvailableUpdate(null);
                return new UpdateCheckResult(UpdateCheckStatus.Unavailable, null);
            }

            if (TryGetBool(root, "draft") == true || TryGetBool(root, "prerelease") == true)
            {
                RecordAvailableUpdate(null);
                return new UpdateCheckResult(UpdateCheckStatus.UpToDate, null);
            }

            string? rawTag = TryGetString(root, "tag_name") ?? TryGetString(root, "name");
            if (!TryNormalizeVersion(rawTag, out string latestVersion, out int[] latestParts))
            {
                RecordAvailableUpdate(null);
                return new UpdateCheckResult(UpdateCheckStatus.Unavailable, null);
            }

            if (!TryNormalizeVersion(_currentVersion, out string currentNormalized, out int[] currentParts))
            {
                RecordAvailableUpdate(null);
                return new UpdateCheckResult(UpdateCheckStatus.Unavailable, null);
            }

            if (CompareVersionParts(latestParts, currentParts) <= 0)
            {
                RecordAvailableUpdate(null);
                return new UpdateCheckResult(UpdateCheckStatus.UpToDate, null);
            }

            string releaseUrl = NormalizeReleaseUrl(TryGetString(root, "html_url"));
            string? releaseTitle = TrimToNull(TryGetString(root, "name"));
            string? rawBody = TryGetString(root, "body");
            string? releaseSummary = SummarizeReleaseNotes(rawBody);
            string? releaseNotesMarkdown = NormalizeReleaseNotesMarkdown(rawBody);

            var info = new AppUpdateInfo(
                currentNormalized,
                latestVersion,
                releaseUrl,
                releaseTitle,
                releaseSummary,
                releaseNotesMarkdown);
            RecordAvailableUpdate(info);
            return new UpdateCheckResult(UpdateCheckStatus.UpdateAvailable, info);
        }
        catch
        {
            RecordAvailableUpdate(null);
            return new UpdateCheckResult(UpdateCheckStatus.Unavailable, null);
        }
    }

    /// <summary>请求 GitHub Releases 最新版本；请求失败、超时或无更新时静默返回 null。</summary>
    public async Task<AppUpdateInfo?> CheckForUpdateAsync(CancellationToken cancellationToken = default)
    {
        UpdateCheckResult result = await CheckForUpdateWithStatusAsync(cancellationToken).ConfigureAwait(false);
        return result.UpdateInfo;
    }

    public static bool TryCompareVersions(string? left, string? right, out int comparison)
    {
        comparison = 0;
        if (!TryNormalizeVersion(left, out _, out int[] leftParts) ||
            !TryNormalizeVersion(right, out _, out int[] rightParts))
        {
            return false;
        }

        comparison = CompareVersionParts(leftParts, rightParts);
        return true;
    }

    public static bool TryNormalizeVersion(string? rawVersion, out string normalized) =>
        TryNormalizeVersion(rawVersion, out normalized, out _);

    private static bool TryNormalizeVersion(string? rawVersion, out string normalized, out int[] parts)
    {
        normalized = string.Empty;
        parts = [];
        if (string.IsNullOrWhiteSpace(rawVersion))
            return false;

        string trimmed = rawVersion.Trim();
        if (trimmed.StartsWith("v", StringComparison.OrdinalIgnoreCase))
            trimmed = trimmed[1..].TrimStart();

        int suffixIndex = trimmed.IndexOfAny(['-', '+']);
        string core = suffixIndex >= 0 ? trimmed[..suffixIndex] : trimmed;
        if (string.IsNullOrWhiteSpace(core))
            return false;

        string[] segments = core.Split('.', StringSplitOptions.TrimEntries);
        if (segments.Length is < 1 or > 4)
            return false;

        int[] parsed = new int[4];
        for (int i = 0; i < segments.Length; i++)
        {
            if (!int.TryParse(segments[i], out int value) || value < 0)
                return false;
            parsed[i] = value;
        }

        parts = parsed;
        normalized = string.Join('.', segments.Select((_, idx) => parsed[idx]));
        return true;
    }

    private static int CompareVersionParts(int[] left, int[] right)
    {
        int length = Math.Max(left.Length, right.Length);
        for (int i = 0; i < length; i++)
        {
            int l = i < left.Length ? left[i] : 0;
            int r = i < right.Length ? right[i] : 0;
            if (l != r)
                return l.CompareTo(r);
        }
        return 0;
    }

    private static string ResolveCurrentVersion(string? explicitVersion)
    {
        if (TryNormalizeVersion(explicitVersion, out string normalized, out _))
            return normalized;

        Assembly assembly = typeof(UpdateCheckService).Assembly;
        string? informational = assembly
            .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?
            .InformationalVersion;
        if (TryNormalizeVersion(informational, out normalized, out _))
            return normalized;

        Version? asmVersion = assembly.GetName().Version;
        if (asmVersion is not null)
        {
            string formatted = asmVersion.Revision > 0
                ? $"{asmVersion.Major}.{asmVersion.Minor}.{Math.Max(0, asmVersion.Build)}.{asmVersion.Revision}"
                : $"{asmVersion.Major}.{asmVersion.Minor}.{Math.Max(0, asmVersion.Build)}";
            if (TryNormalizeVersion(formatted, out normalized, out _))
                return normalized;
        }

        return "1.2.2";
    }

    private static string NormalizeReleaseUrl(string? rawUrl)
    {
        if (string.IsNullOrWhiteSpace(rawUrl) ||
            !Uri.TryCreate(rawUrl.Trim(), UriKind.Absolute, out Uri? uri))
        {
            return LatestReleaseFallbackUrl;
        }

        bool isHttps = uri.Scheme.Equals(Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase);
        bool isGitHubHost = uri.Host.Equals("github.com", StringComparison.OrdinalIgnoreCase) ||
                            uri.Host.EndsWith(".github.com", StringComparison.OrdinalIgnoreCase);
        return isHttps && isGitHubHost ? uri.ToString() : LatestReleaseFallbackUrl;
    }

    private static string? NormalizeReleaseNotesMarkdown(string? rawBody)
    {
        if (string.IsNullOrWhiteSpace(rawBody))
            return null;

        string normalized = rawBody.Replace("\r\n", "\n", StringComparison.Ordinal)
            .Replace('\r', '\n')
            .Trim();
        return normalized.Length == 0 ? null : normalized;
    }

    private static string? SummarizeReleaseNotes(string? rawBody)
    {
        if (string.IsNullOrWhiteSpace(rawBody))
            return null;

        string compact = WhitespaceRegex().Replace(rawBody, " ").Trim();
        if (compact.Length == 0)
            return null;

        const int maxLength = 240;
        return compact.Length <= maxLength
            ? compact
            : compact[..(maxLength - 3)].TrimEnd() + "...";
    }

    private static string? TryGetString(JsonElement element, string propertyName) =>
        element.TryGetProperty(propertyName, out JsonElement prop) && prop.ValueKind == JsonValueKind.String
            ? prop.GetString()
            : null;

    private static bool? TryGetBool(JsonElement element, string propertyName)
    {
        if (!element.TryGetProperty(propertyName, out JsonElement prop))
            return null;

        return prop.ValueKind switch
        {
            JsonValueKind.True => true,
            JsonValueKind.False => false,
            _ => null
        };
    }

    private static string? TrimToNull(string? value) =>
        string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    [GeneratedRegex(@"\s+")]
    private static partial Regex WhitespaceRegex();

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        _httpClient.Dispose();
    }
}
