using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace Siua.Services;

/// <summary>描述 PyPI 上可用的 Pix2Text 版本条目。</summary>
public sealed record Pix2TextReleaseVersion(string Version, string? ReleaseDate, bool IsRecommended);

/// <summary>封装可下载 Pix2Text 版本列表及回退状态。</summary>
public sealed record Pix2TextVersionCatalogResult(IReadOnlyList<Pix2TextReleaseVersion> Versions, bool IsFallback);

/// <summary>从 PyPI 镜像获取 Pix2Text 可下载版本列表，失败时静默回退到推荐版本。</summary>
public sealed class Pix2TextVersionCatalogService : IDisposable
{
    public const string RecommendedVersion = "1.1.7";

    private static readonly string[] DefaultCatalogUrls =
    [
        "https://pypi.tuna.tsinghua.edu.cn/pypi/pix2text/json",
        "https://pypi.org/pypi/pix2text/json"
    ];

    private static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(8);
    private readonly HttpClient _httpClient;
    private readonly GlobalSettings? _settings;
    private bool _disposed;

    public Pix2TextVersionCatalogService(HttpMessageHandler? handler = null)
        : this(settings: null, handler)
    {
    }

    public Pix2TextVersionCatalogService(GlobalSettings? settings, HttpMessageHandler? handler = null)
    {
        _settings = settings;
        _httpClient = handler is null
            ? new HttpClient()
            : new HttpClient(handler, disposeHandler: false);
        _httpClient.Timeout = RequestTimeout;
        _httpClient.DefaultRequestHeaders.UserAgent.Clear();
        _httpClient.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("Siua", "2.0.1"));
        _httpClient.DefaultRequestHeaders.Accept.Clear();
        _httpClient.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
    }

    public async Task<Pix2TextVersionCatalogResult> FetchAvailableVersionsAsync(CancellationToken cancellationToken = default)
    {
        if (_disposed)
            return FallbackResult();

        foreach (string url in BuildCatalogUrls())
        {
            try
            {
                using var request = new HttpRequestMessage(HttpMethod.Get, url);
                using var response = await _httpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken)
                    .ConfigureAwait(false);
                if (!response.IsSuccessStatusCode)
                    continue;

                await using Stream stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
                using JsonDocument doc = await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken)
                    .ConfigureAwait(false);

                IReadOnlyList<Pix2TextReleaseVersion> parsed = ParseCatalog(doc.RootElement);
                if (parsed.Count > 0)
                    return new Pix2TextVersionCatalogResult(parsed, IsFallback: false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                return FallbackResult();
            }
            catch
            {
                // 尝试下一个镜像源或回退默认列表。
            }
        }

        return FallbackResult();
    }

    private static Pix2TextVersionCatalogResult FallbackResult() =>
        new([new Pix2TextReleaseVersion(RecommendedVersion, null, IsRecommended: true)], IsFallback: true);

    private IEnumerable<string> BuildCatalogUrls()
    {
        if (_settings is { UseChinaMirrorAcceleration: false } &&
            !string.IsNullOrWhiteSpace(_settings.PyPiMirrorUrl) &&
            Uri.TryCreate(_settings.PyPiMirrorUrl.Trim(), UriKind.Absolute, out Uri? mirrorUri))
        {
            string basePath = mirrorUri.GetLeftPart(UriPartial.Authority).TrimEnd('/');
            string path = mirrorUri.AbsolutePath.TrimEnd('/');
            if (path.EndsWith("/simple", StringComparison.OrdinalIgnoreCase))
                path = path[..^"/simple".Length];
            yield return $"{basePath}{path}/pypi/pix2text/json";
        }

        foreach (string url in DefaultCatalogUrls)
            yield return url;
    }

    private static IReadOnlyList<Pix2TextReleaseVersion> ParseCatalog(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object ||
            !root.TryGetProperty("releases", out JsonElement releases) ||
            releases.ValueKind != JsonValueKind.Object)
        {
            return [];
        }

        var candidates = new List<(int[] Parts, string Version, string? ReleaseDate)>();
        foreach (JsonProperty entry in releases.EnumerateObject())
        {
            if (!TryParseStableVersion(entry.Name, out int[] parts))
                continue;

            if (entry.Value.ValueKind != JsonValueKind.Array || entry.Value.GetArrayLength() == 0)
                continue;

            bool hasActiveFile = false;
            string? latestUploadDate = null;
            foreach (JsonElement file in entry.Value.EnumerateArray())
            {
                if (file.ValueKind != JsonValueKind.Object)
                    continue;

                if (file.TryGetProperty("yanked", out JsonElement yankedProp) &&
                    yankedProp.ValueKind == JsonValueKind.True)
                {
                    continue;
                }

                hasActiveFile = true;
                if (file.TryGetProperty("upload_time_iso_8601", out JsonElement timeProp) &&
                    timeProp.ValueKind == JsonValueKind.String &&
                    DateTimeOffset.TryParse(timeProp.GetString(), out DateTimeOffset dto))
                {
                    string formatted = dto.UtcDateTime.ToString("yyyy-MM-dd");
                    if (latestUploadDate is null || string.CompareOrdinal(formatted, latestUploadDate) > 0)
                        latestUploadDate = formatted;
                }
            }

            if (hasActiveFile)
                candidates.Add((parts, entry.Name.Trim(), latestUploadDate));
        }

        if (candidates.Count == 0)
            return [];

        candidates.Sort((a, b) => CompareVersionParts(b.Parts, a.Parts));

        var result = candidates
            .Take(12)
            .Select(c => new Pix2TextReleaseVersion(
                c.Version,
                c.ReleaseDate,
                string.Equals(c.Version, RecommendedVersion, StringComparison.OrdinalIgnoreCase)))
            .ToList();

        if (!result.Any(r => string.Equals(r.Version, RecommendedVersion, StringComparison.OrdinalIgnoreCase)))
        {
            var recommendedCandidate = candidates.FirstOrDefault(c =>
                string.Equals(c.Version, RecommendedVersion, StringComparison.OrdinalIgnoreCase));
            var recommended = new Pix2TextReleaseVersion(
                RecommendedVersion,
                recommendedCandidate.ReleaseDate,
                IsRecommended: true);

            if (result.Count >= 12)
                result[^1] = recommended;
            else
                result.Add(recommended);
        }

        return result;
    }

    private static bool TryParseStableVersion(string rawVersion, out int[] parts)
    {
        parts = [];
        if (string.IsNullOrWhiteSpace(rawVersion))
            return false;

        string trimmed = rawVersion.Trim();
        if (trimmed.Contains('-') || trimmed.Contains('+'))
            return false;

        string[] segments = trimmed.Split('.', StringSplitOptions.TrimEntries);
        if (segments.Length is < 2 or > 4)
            return false;

        var parsed = new int[4];
        for (int i = 0; i < segments.Length; i++)
        {
            if (segments[i].Length == 0 || !segments[i].All(char.IsAsciiDigit) ||
                !int.TryParse(segments[i], out int val) || val < 0)
            {
                return false;
            }
            parsed[i] = val;
        }

        parts = parsed;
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

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        _httpClient.Dispose();
    }
}
