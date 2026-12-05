using System;
using System.Globalization;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.PhantomLibrary.Clients;

/// <summary>
/// HTTP implementation of <see cref="IGostreamClient"/>. Resolves the gostream
/// base URL per-call from the live plugin configuration so operator edits in
/// the dashboard take effect without a restart.
/// </summary>
public sealed class GostreamClient : IGostreamClient
{
    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    private readonly HttpClient _http;
    private readonly ILogger<GostreamClient> _logger;
    private readonly Func<string> _baseUrlProvider;
    private readonly Func<string> _tokenProvider;
    private Lazy<Task<bool>>? _vaultModeProbe;
    private readonly object _vaultProbeLock = new();

    /// <summary>
    /// Environment variable consulted for the gostream library token when the
    /// live plugin configuration leaves <c>GostreamApiToken</c> empty. Wired onto
    /// the jellyfin container (both colors) from the <c>gostream-library-token</c>
    /// secret so a fresh pod authenticates even before the operator hand-sets the
    /// PVC-persisted config value.
    /// </summary>
    internal const string TokenEnvVar = "GOSTREAM_LIBRARY_TOKEN";

    public GostreamClient(HttpClient http, ILogger<GostreamClient> logger)
        : this(
            http,
            logger,
            () => Plugin.Instance?.Configuration.GostreamBaseUrl ?? string.Empty,
            () => ResolveGostreamToken(Plugin.Instance?.Configuration.GostreamApiToken))
    {
    }

    /// <summary>
    /// Resolves the gostream library token: the live config value when it is set,
    /// otherwise the <see cref="TokenEnvVar"/> environment variable. This makes a
    /// fresh pod with an empty (never-templated) PVC config value still
    /// authenticate against gostream, closing the outage where an empty
    /// <c>GostreamApiToken</c> produced a 401 <c>missing_or_invalid_token</c> on
    /// every materialise validation.
    /// </summary>
    /// <param name="configToken">The token from live plugin configuration, if any.</param>
    /// <returns>The resolved token, or empty string when neither source provides one.</returns>
    internal static string ResolveGostreamToken(string? configToken)
    {
        if (!string.IsNullOrWhiteSpace(configToken))
        {
            return configToken;
        }

        var envToken = Environment.GetEnvironmentVariable(TokenEnvVar);
        return string.IsNullOrWhiteSpace(envToken) ? string.Empty : envToken;
    }

    // Test-friendly ctor: internal so ActivatorUtilities ignores it during DI resolution.
    internal GostreamClient(HttpClient http, ILogger<GostreamClient> logger, Func<string> baseUrlProvider)
        : this(http, logger, baseUrlProvider, () => string.Empty)
    {
    }

    internal GostreamClient(HttpClient http, ILogger<GostreamClient> logger, Func<string> baseUrlProvider, Func<string> tokenProvider)
    {
        _http = http;
        _logger = logger;
        _baseUrlProvider = baseUrlProvider;
        _tokenProvider = tokenProvider;
    }

    public async Task<GostreamAddResult> AddAsync(GostreamAddRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        var url = BuildUrl("/api/library/add");

        HttpResponseMessage? response = null;
        try
        {
            response = await PostWithOneRetryAsync(url, request, ct).ConfigureAwait(false);

            var status = (int)response.StatusCode;
            if (status == 200 || status == 409)
            {
                var body = await response.Content.ReadFromJsonAsync<AddResponseDto>(JsonOpts, ct).ConfigureAwait(false)
                    ?? throw new GostreamServerException(status, "gostream /api/library/add returned empty body");
                ValidateAddResponse(body);
                return new GostreamAddResult
                {
                    StubPath = body.StubPath!,
                    FusePath = body.FusePath!,
                    Hash = body.Hash!,
                    Size = body.Size,
                    AlreadyExisted = status == 409,
                };
            }

            var errText = await SafeReadErrorAsync(response, ct).ConfigureAwait(false);
            switch (status)
            {
                case 504:
                    throw new GostreamTimeoutException($"gostream timeout: {errText}");
                case 422:
                    throw new GostreamNoValidFilesException($"gostream no_valid_files: {errText}");
                case 400:
                case 405:
                case 415:
                    throw new GostreamBadRequestException($"gostream {status}: {errText}");
                default:
                    throw new GostreamServerException(status, $"gostream {status}: {errText}");
            }
        }
        finally
        {
            response?.Dispose();
        }
    }

    public async Task<GostreamValidateResult> ValidateAsync(GostreamValidateRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        var url = BuildUrl("/api/library/validate");

        using var response = await PostJsonAsync(url, request, ct).ConfigureAwait(false);
        var status = (int)response.StatusCode;
        if (status == 200)
        {
            var body = await response.Content.ReadFromJsonAsync<ValidateResponseDto>(JsonOpts, ct).ConfigureAwait(false)
                ?? throw new GostreamServerException(status, "gostream /api/library/validate returned empty body");
            return ToValidateResult(body);
        }

        var errText = await SafeReadErrorAsync(response, ct).ConfigureAwait(false);
        switch (status)
        {
            case 400:
            case 401:
            case 403:
            case 404:
            case 405:
            case 415:
                throw new GostreamBadRequestException($"gostream validate {status}: {errText}");
            case 504:
                return new GostreamValidateResult
                {
                    Status = "transient",
                    Reason = "metadata_timeout",
                    ValidationSessionId = request.ValidationSessionId,
                };
            default:
                if (status >= 500)
                {
                    return new GostreamValidateResult
                    {
                        Status = "transient",
                        Reason = "gostream_server_error",
                        ValidationSessionId = request.ValidationSessionId,
                    };
                }

                throw new GostreamServerException(status, $"gostream validate {status}: {errText}");
        }
    }

    public async Task ReleaseValidationAsync(GostreamValidationReleaseRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (string.IsNullOrWhiteSpace(request.Hash))
        {
            return;
        }

        var url = BuildUrl("/api/library/validate/release");
        using var response = await PostJsonAsync(url, request, ct).ConfigureAwait(false);
        var status = (int)response.StatusCode;
        if (status >= 200 && status < 300)
        {
            return;
        }

        var err = await SafeReadErrorAsync(response, ct).ConfigureAwait(false);
        if (status >= 500)
        {
            throw new GostreamServerException(status, $"gostream validation release {status}: {err}");
        }

        throw new GostreamBadRequestException($"gostream validation release {status}: {err}");
    }

    public async Task RemoveAsync(string stubPath, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(stubPath))
        {
            throw new ArgumentException("stubPath required", nameof(stubPath));
        }

        var url = BuildUrl("/api/library/remove");
        using var response = await PostJsonAsync(url, new { stub_path = stubPath }, ct).ConfigureAwait(false);
        var status = (int)response.StatusCode;
        if (status == 204 || status == 200)
        {
            return;
        }

        if (status == 404)
        {
            _logger.LogDebug("gostream /api/library/remove 404 for {Stub} (already gone)", stubPath);
            return;
        }

        var err = await SafeReadErrorAsync(response, ct).ConfigureAwait(false);
        if (status >= 500)
        {
            throw new GostreamServerException(status, $"gostream remove {status}: {err}");
        }

        throw new GostreamBadRequestException($"gostream remove {status}: {err}");
    }

    public async Task<bool> ProbeAsync(CancellationToken ct)
    {
        // Try OPTIONS on the add endpoint. The gostream handler responds 405 to
        // anything but POST, which we treat as "endpoint present". Any HTTP
        // response counts as reachable; only transport errors mean "absent".
        var url = BuildUrl("/api/library/add");
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Options, url);
            using var resp = await _http.SendAsync(req, ct).ConfigureAwait(false);
            return true;
        }
        catch (HttpRequestException ex)
        {
            _logger.LogDebug(ex, "gostream probe failed");
            return false;
        }
        catch (TaskCanceledException ex) when (!ct.IsCancellationRequested)
        {
            _logger.LogDebug(ex, "gostream probe timed out");
            return false;
        }
    }

    public async Task PrestageAsync(string stubPath, int priority, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(stubPath))
        {
            throw new ArgumentException("stubPath required", nameof(stubPath));
        }

        var url = BuildUrl("/api/library/prestage");
        using var content = JsonContent.Create(new { stub_path = stubPath, priority });
        using var response = await _http.PostAsync(url, content, ct).ConfigureAwait(false);
        var status = (int)response.StatusCode;
        if (status >= 200 && status < 300)
        {
            return;
        }

        var err = await SafeReadErrorAsync(response, ct).ConfigureAwait(false);
        if (status >= 500)
        {
            throw new GostreamServerException(status, $"gostream prestage {status}: {err}");
        }

        throw new GostreamBadRequestException($"gostream prestage {status}: {err}");
    }

    public async Task UnprestageAsync(string stubPath, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(stubPath))
        {
            throw new ArgumentException("stubPath required", nameof(stubPath));
        }

        var url = BuildUrl("/api/library/unprestage");
        using var content = JsonContent.Create(new { stub_path = stubPath });
        using var response = await _http.PostAsync(url, content, ct).ConfigureAwait(false);
        var status = (int)response.StatusCode;
        if (status >= 200 && status < 300)
        {
            return;
        }

        if (status == 404)
        {
            _logger.LogDebug("gostream /api/library/unprestage 404 for {Stub} (already gone)", stubPath);
            return;
        }

        var err = await SafeReadErrorAsync(response, ct).ConfigureAwait(false);
        if (status >= 500)
        {
            throw new GostreamServerException(status, $"gostream unprestage {status}: {err}");
        }

        throw new GostreamBadRequestException($"gostream unprestage {status}: {err}");
    }

    public async Task<GostreamTorrentStats?> GetTorrentStatsAsync(string infoHash, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(infoHash))
        {
            throw new ArgumentException("infoHash required", nameof(infoHash));
        }

        var url = BuildUrl("/api/library/stats?hash=" + Uri.EscapeDataString(infoHash));
        using var message = new HttpRequestMessage(HttpMethod.Get, url);
        AddLibraryAuthHeader(message);
        using var response = await _http.SendAsync(message, ct).ConfigureAwait(false);
        var status = (int)response.StatusCode;
        if (status == 200)
        {
            var body = await response.Content.ReadFromJsonAsync<StatsResponseDto>(JsonOpts, ct).ConfigureAwait(false)
                ?? throw new GostreamServerException(status, "gostream /api/library/stats returned empty body");
            if (string.IsNullOrWhiteSpace(body.Hash))
            {
                throw new GostreamServerException(status, "gostream /api/library/stats returned incomplete response (missing hash)");
            }

            return new GostreamTorrentStats
            {
                Hash = body.Hash!,
                Peers = body.Peers,
                Seeders = body.Seeders,
                DownloadRateBytesPerSec = body.DownloadRateBytesPerSec,
                BytesCompleted = body.BytesCompleted,
                Size = body.Size,
                ReadOffset = body.ReadOffset,
                BufferedAheadBytes = body.BufferedAheadBytes,
                BufferedAheadSeconds = body.BufferedAheadSeconds,
                StreamState = body.StreamState,
                LastReadAt = body.LastReadAt,
                TorrentSampledAt = body.TorrentSampledAt,
                StreamSampledAt = body.StreamSampledAt,
            };
        }

        if (status == 404)
        {
            return null;
        }

        var err = await SafeReadErrorAsync(response, ct).ConfigureAwait(false);
        if (status >= 500)
        {
            throw new GostreamServerException(status, $"gostream stats {status}: {err}");
        }

        throw new GostreamBadRequestException($"gostream stats {status}: {err}");
    }

    public async Task<GostreamReadOutcomeLookup> GetLastReadOutcomeAsync(string infoHash, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(infoHash))
        {
            throw new ArgumentException("infoHash required", nameof(infoHash));
        }

        var url = BuildUrl("/api/library/stats?hash=" + Uri.EscapeDataString(infoHash));
        using var message = new HttpRequestMessage(HttpMethod.Get, url);
        AddLibraryAuthHeader(message);
        HttpResponseMessage response;
        try
        {
            response = await _http.SendAsync(message, ct).ConfigureAwait(false);
        }
        catch (HttpRequestException ex)
        {
            _logger.LogDebug(ex, "gostream last_read_outcome lookup failed for {Hash}", infoHash);
            return new GostreamReadOutcomeLookup(GostreamReadOutcomeAvailability.Unreachable, false, null);
        }

        using (response)
        {
            var status = (int)response.StatusCode;
            if (status != 200 && status != 404)
            {
                _logger.LogDebug("gostream last_read_outcome lookup for {Hash} returned {Status}", infoHash, status);
                return new GostreamReadOutcomeLookup(GostreamReadOutcomeAvailability.Unreachable, false, null);
            }

            ReadOutcomeEnvelopeDto? body;
            try
            {
                body = await response.Content.ReadFromJsonAsync<ReadOutcomeEnvelopeDto>(JsonOpts, ct).ConfigureAwait(false);
            }
            catch (JsonException)
            {
                body = null;
            }

            // A plain route 404 ("404 page not found") is NOT the typed hash-not-loaded
            // answer: the running image predates the contract. Same for any 200/404 whose
            // body is not the documented JSON shape.
            var typed404 = status == 404 && string.Equals(body?.Error, "torrent_not_found", StringComparison.Ordinal);
            var valid200 = status == 200 && !string.IsNullOrWhiteSpace(body?.Hash);
            if (!typed404 && !valid200)
            {
                return new GostreamReadOutcomeLookup(GostreamReadOutcomeAvailability.ContractUnavailable, false, null);
            }

            var dto = body!.LastReadOutcome;
            GostreamReadOutcome? outcome = null;
            if (dto is not null && !string.IsNullOrWhiteSpace(dto.Cause) && dto.Offset is { } off && dto.ObservedAt is { } at)
            {
                outcome = new GostreamReadOutcome
                {
                    Cause = dto.Cause!,
                    FileId = dto.FileId,
                    Offset = off,
                    Length = dto.Length,
                    Bytes = dto.Bytes,
                    ObservedAt = at,
                };
            }

            return new GostreamReadOutcomeLookup(GostreamReadOutcomeAvailability.Answered, valid200, outcome);
        }
    }

    public Task<bool> IsVaultModePresentAsync(CancellationToken ct)
    {
        // Probe /api/library/prestage/status?stub_path=__probe__ once per
        // process and cache the answer. Vault Mode-present servers respond
        // 404 with a JSON body ("no such stub"); absent servers respond
        // 404 with non-JSON, 405, or fail at the transport layer.
        Lazy<Task<bool>> lazy;
        lock (_vaultProbeLock)
        {
            lazy = _vaultModeProbe ??= new Lazy<Task<bool>>(() => ProbeVaultModeAsync(CancellationToken.None));
        }

        return lazy.Value.WaitAsync(ct);
    }

    private async Task<bool> ProbeVaultModeAsync(CancellationToken ct)
    {
        try
        {
            var url = BuildUrl("/api/library/prestage/status?stub_path=__probe__");
            using var resp = await _http.GetAsync(url, ct).ConfigureAwait(false);
            var status = (int)resp.StatusCode;
            if (status == 404)
            {
                // 404 with JSON body => Vault Mode handler present, no record.
                // 404 with non-JSON => handler absent / generic Not Found page.
                var contentType = resp.Content.Headers.ContentType?.MediaType ?? string.Empty;
                if (contentType.Contains("json", StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }

                try
                {
                    var body = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
                    if (!string.IsNullOrWhiteSpace(body))
                    {
                        using var doc = JsonDocument.Parse(body);
                        return true;
                    }
                }
                catch (JsonException)
                {
                    return false;
                }

                return false;
            }

            if (status == 405)
            {
                return false;
            }

            return status >= 200 && status < 300;
        }
        catch (HttpRequestException ex)
        {
            _logger.LogDebug(ex, "vault-mode probe transport failure");
            return false;
        }
        catch (TaskCanceledException ex)
        {
            _logger.LogDebug(ex, "vault-mode probe timed out");
            return false;
        }
        catch (InvalidOperationException ex)
        {
            // base URL not configured
            _logger.LogDebug(ex, "vault-mode probe config missing");
            return false;
        }
    }

    // ---- internals ----

    private async Task<HttpResponseMessage> PostWithOneRetryAsync(string url, GostreamAddRequest request, CancellationToken ct)
    {
        HttpResponseMessage response = await PostJsonAsync(url, request, ct).ConfigureAwait(false);
        var status = (int)response.StatusCode;
        if (status >= 500 && status != 504)
        {
            response.Dispose();
            _logger.LogWarning("gostream returned {Status}; retrying once after 1s", status);
            await Task.Delay(TimeSpan.FromSeconds(1), ct).ConfigureAwait(false);
            response = await PostJsonAsync(url, request, ct).ConfigureAwait(false);
        }

        return response;
    }

    private async Task<HttpResponseMessage> PostJsonAsync(string url, object request, CancellationToken ct)
    {
        using var message = new HttpRequestMessage(HttpMethod.Post, url)
        {
            Content = JsonContent.Create(request, options: JsonOpts),
        };
        AddLibraryAuthHeader(message);
        return await _http.SendAsync(message, ct).ConfigureAwait(false);
    }

    private void AddLibraryAuthHeader(HttpRequestMessage message)
    {
        var token = _tokenProvider();
        if (!string.IsNullOrWhiteSpace(token))
        {
            message.Headers.TryAddWithoutValidation("X-Gostream-Token", token);
        }
    }

    private static async Task<string> SafeReadErrorAsync(HttpResponseMessage response, CancellationToken ct)
    {
        try
        {
            var body = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(body))
            {
                return string.Empty;
            }

            try
            {
                using var doc = JsonDocument.Parse(body);
                if (doc.RootElement.TryGetProperty("error", out var err))
                {
                    return err.GetString() ?? body;
                }
            }
            catch (JsonException)
            {
            }

            return body;
        }
        catch (HttpRequestException)
        {
            return string.Empty;
        }
    }

    private static GostreamValidateResult ToValidateResult(ValidateResponseDto body)
    {
        if (string.IsNullOrWhiteSpace(body.Status))
        {
            throw new GostreamServerException("gostream /api/library/validate returned incomplete response (missing status)");
        }

        return new GostreamValidateResult
        {
            Status = body.Status!,
            Reason = body.Reason,
            Hash = body.Hash,
            SelectedFile = body.SelectedFile is null
                ? null
                : new GostreamSelectedFile
                {
                    Id = body.SelectedFile.Id,
                    Path = body.SelectedFile.Path,
                    Size = body.SelectedFile.Size,
                    Container = body.SelectedFile.Container,
                },
            AudioTracks = body.AudioTracks ?? Array.Empty<GostreamAudioTrack>(),
            SelectedAudioIndex = body.SelectedAudioIndex,
            SelectedAudioLanguage = body.SelectedAudioLanguage,
            ValidationSessionId = body.ValidationSessionId,
            ValidationLeaseExpiresAt = body.ValidationLeaseExpiresAt,
        };
    }

    private static void ValidateAddResponse(AddResponseDto body)
    {
        if (string.IsNullOrWhiteSpace(body.StubPath)
            || string.IsNullOrWhiteSpace(body.FusePath)
            || string.IsNullOrWhiteSpace(body.Hash)
            || body.Size <= 0)
        {
            throw new GostreamServerException(
                "gostream /api/library/add returned incomplete response (missing required field)");
        }
    }

    private string BuildUrl(string path)
    {
        var baseUrl = _baseUrlProvider();
        if (string.IsNullOrWhiteSpace(baseUrl))
        {
            throw new InvalidOperationException(
                "Gostream base URL is not configured (Dashboard > Plugins > Phantom Library).");
        }

        return string.Format(
            CultureInfo.InvariantCulture,
            "{0}{1}",
            baseUrl.TrimEnd('/'),
            path);
    }

    private sealed class AddResponseDto
    {
        [JsonPropertyName("stub_path")] public string? StubPath { get; init; }
        [JsonPropertyName("fuse_path")] public string? FusePath { get; init; }
        [JsonPropertyName("hash")] public string? Hash { get; init; }
        [JsonPropertyName("size")] public long Size { get; init; }
    }

    private sealed class ValidateResponseDto
    {
        [JsonPropertyName("status")] public string? Status { get; init; }
        [JsonPropertyName("reason")] public string? Reason { get; init; }
        [JsonPropertyName("hash")] public string? Hash { get; init; }
        [JsonPropertyName("selected_file")] public SelectedFileDto? SelectedFile { get; init; }
        [JsonPropertyName("audio_tracks")] public GostreamAudioTrack[]? AudioTracks { get; init; }
        [JsonPropertyName("selected_audio_index")] public int? SelectedAudioIndex { get; init; }
        [JsonPropertyName("selected_audio_language")] public string? SelectedAudioLanguage { get; init; }
        [JsonPropertyName("validation_session_id")] public string? ValidationSessionId { get; init; }
        [JsonPropertyName("validation_lease_expires_at")] public DateTimeOffset? ValidationLeaseExpiresAt { get; init; }
    }

    private sealed class StatsResponseDto
    {
        [JsonPropertyName("hash")] public string? Hash { get; init; }
        [JsonPropertyName("peers")] public int? Peers { get; init; }
        [JsonPropertyName("seeders")] public int? Seeders { get; init; }
        [JsonPropertyName("download_rate_bytes_per_sec")] public double? DownloadRateBytesPerSec { get; init; }
        [JsonPropertyName("bytes_completed")] public long? BytesCompleted { get; init; }
        [JsonPropertyName("size")] public long? Size { get; init; }
        [JsonPropertyName("read_offset")] public long? ReadOffset { get; init; }
        [JsonPropertyName("buffered_ahead_bytes")] public long? BufferedAheadBytes { get; init; }
        [JsonPropertyName("buffered_ahead_seconds")] public double? BufferedAheadSeconds { get; init; }
        [JsonPropertyName("stream_state")] public string? StreamState { get; init; }
        [JsonPropertyName("last_read_at")] public DateTimeOffset? LastReadAt { get; init; }
        [JsonPropertyName("torrent_sampled_at")] public DateTimeOffset? TorrentSampledAt { get; init; }
        [JsonPropertyName("stream_sampled_at")] public DateTimeOffset? StreamSampledAt { get; init; }
    }

    private sealed class ReadOutcomeEnvelopeDto
    {
        [JsonPropertyName("hash")] public string? Hash { get; init; }
        [JsonPropertyName("error")] public string? Error { get; init; }
        [JsonPropertyName("last_read_outcome")] public ReadOutcomeDto? LastReadOutcome { get; init; }
    }

    private sealed class ReadOutcomeDto
    {
        [JsonPropertyName("cause")] public string? Cause { get; init; }
        [JsonPropertyName("file_id")] public int? FileId { get; init; }
        [JsonPropertyName("offset")] public long? Offset { get; init; }
        [JsonPropertyName("length")] public long? Length { get; init; }
        [JsonPropertyName("bytes")] public long? Bytes { get; init; }
        [JsonPropertyName("observed_at")] public DateTimeOffset? ObservedAt { get; init; }
    }

    private sealed class SelectedFileDto
    {
        [JsonPropertyName("id")] public int? Id { get; init; }
        [JsonPropertyName("path")] public string? Path { get; init; }
        [JsonPropertyName("size")] public long? Size { get; init; }
        [JsonPropertyName("container")] public string? Container { get; init; }
    }
}
