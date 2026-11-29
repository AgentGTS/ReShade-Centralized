using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace ReShadeCentralized;

public sealed class RuntimeUpdateService : IDisposable {
    private const int MaximumResponseBytes = 1024 * 1024;
    private static readonly Uri TagsEndpoint = new("https://api.github.com/repos/crosire/reshade/tags?per_page=100");
    private static readonly Regex StableTag = new(@"\Av?[0-9]+\.[0-9]+\.[0-9]+\z");
    private static readonly long MaximumResetTimestamp = DateTimeOffset.MaxValue.ToUnixTimeSeconds();
    private readonly HttpClient client;
    private (EntityTagHeaderValue Tag, Version Version)? cachedResponse;

    public DateTimeOffset NextAllowedCheck { get; private set; } = DateTimeOffset.MinValue;

    public RuntimeUpdateService() {
        client = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false });
        client.Timeout = Timeout.InfiniteTimeSpan;
        client.DefaultRequestHeaders.UserAgent.ParseAdd(
            "ReShadeCentralized (+https://github.com/AgentGTS/ReShade-Centralized)");
        client.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));
        client.DefaultRequestHeaders.Add("X-GitHub-Api-Version", "2022-11-28");
    }

    public async Task<Version> CheckAsync(CancellationToken cancellationToken) {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(10));
        deadline.Token.ThrowIfCancellationRequested();
        if (DateTimeOffset.UtcNow < NextAllowedCheck) {
            throw new HttpRequestException("GitHub's update-check rate limit has not yet reset.", null,
                HttpStatusCode.TooManyRequests);
        }

        using var request = new HttpRequestMessage(HttpMethod.Get, TagsEndpoint);
        var cached = cachedResponse;
        if (cached is { } previous)
            request.Headers.IfNoneMatch.Add(previous.Tag);

        using HttpResponseMessage response = await client.SendAsync(
            request,
            HttpCompletionOption.ResponseHeadersRead,
            deadline.Token).ConfigureAwait(false);
        if (response.RequestMessage?.RequestUri is Uri actual
            && (!actual.IsAbsoluteUri || actual.AbsoluteUri != TagsEndpoint.AbsoluteUri))
            throw new InvalidDataException("The ReShade update check reached an untrusted address.");

        bool rateLimited = response.StatusCode is HttpStatusCode.Forbidden or HttpStatusCode.TooManyRequests;
        bool exhausted = response.Headers.TryGetValues("X-RateLimit-Remaining", out var remaining)
            && remaining.Any(value => value.Trim() == "0");
        NextAllowedCheck = rateLimited || exhausted ? RetryAfter(response) : DateTimeOffset.MinValue;

        if (response.StatusCode == HttpStatusCode.NotModified) {
            deadline.Token.ThrowIfCancellationRequested();
            return cached?.Version ?? throw new InvalidDataException("GitHub returned an uncached update-check response.");
        }

        response.EnsureSuccessStatusCode();
        if (response.StatusCode != HttpStatusCode.OK)
            throw new InvalidDataException("The ReShade version response is incomplete.");

        if (response.Content.Headers.ContentLength is long length && length > MaximumResponseBytes)
            throw new InvalidDataException("The ReShade version response is too large.");

        await using Stream source = await response.Content.ReadAsStreamAsync(deadline.Token).ConfigureAwait(false);
        using var content = new MemoryStream();
        byte[] buffer = new byte[8192];
        int count;
        while ((count = await source.ReadAsync(buffer, deadline.Token).ConfigureAwait(false)) != 0) {
            if (content.Length + count > MaximumResponseBytes)
                throw new InvalidDataException("The ReShade version response is too large.");

            content.Write(buffer, 0, count);
        }

        Version latest = ParseTags(content.GetBuffer().AsMemory(0, (int)content.Length));
        deadline.Token.ThrowIfCancellationRequested();
        cachedResponse = response.Headers.ETag is { } tag ? (tag, latest) : null;
        return latest;
    }

    private static Version ParseTags(ReadOnlyMemory<byte> content) {
        using JsonDocument document = JsonDocument.Parse(content);
        if (document.RootElement.ValueKind != JsonValueKind.Array)
            throw new InvalidDataException("GitHub returned invalid ReShade version metadata.");

        Version? latest = null;
        foreach (JsonElement tag in document.RootElement.EnumerateArray()) {
            if (tag.ValueKind != JsonValueKind.Object || !tag.TryGetProperty("name", out JsonElement name)
                || name.ValueKind != JsonValueKind.String)
                throw new InvalidDataException("GitHub returned an invalid ReShade version tag.");

            string text = name.GetString()!;
            if (text.Length > 64 || !StableTag.IsMatch(text))
                continue;

            ReadOnlySpan<char> number = text.AsSpan(text.StartsWith('v') ? 1 : 0);
            if (!Version.TryParse(number, out Version? candidate))
                throw new InvalidDataException("GitHub returned an invalid ReShade version number.");

            if (latest == null || candidate > latest)
                latest = candidate;
        }

        return latest ?? throw new InvalidDataException("GitHub returned no stable ReShade version tags.");
    }

    private static DateTimeOffset RetryAfter(HttpResponseMessage response) {
        DateTimeOffset now = DateTimeOffset.UtcNow;
        DateTimeOffset next = now;
        RetryConditionHeaderValue? retry = response.Headers.RetryAfter;
        if (retry?.Date is DateTimeOffset date && date > next)
            next = date;
        if (retry?.Delta is TimeSpan delay && delay > TimeSpan.Zero) {
            DateTimeOffset requested = delay > DateTimeOffset.MaxValue - now
                ? DateTimeOffset.MaxValue : now.Add(delay);
            if (requested > next)
                next = requested;
        }
        if (response.Headers.TryGetValues("X-RateLimit-Reset", out var values)) {
            foreach (string value in values) {
                if (long.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out long seconds)
                    && seconds >= 0 && seconds <= MaximumResetTimestamp) {
                    DateTimeOffset reset = DateTimeOffset.FromUnixTimeSeconds(seconds);
                    if (reset > next)
                        next = reset;
                }
            }
        }

        return next == now ? now.AddHours(1) : next;
    }

    public void Dispose() => client.Dispose();
}
