using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;

namespace Manteq;

public sealed class ManteqClient
{
    public const string SdkName = "manteq-dotnet";
    public const string SdkVersion = "0.1.0";
    public const string ApiVersion = "2026-11-23";
    public const string DefaultBaseUrl = "https://manteq.wareed.io";
    public const int MaxResponseBytes = 10 * 1024 * 1024;
    private static readonly TimeSpan MaxRetryWait = TimeSpan.FromSeconds(30);

    private readonly string _apiKey;
    private readonly string _baseUrl;
    private readonly string _apiVersion;
    private readonly int _maxRetries;
    private readonly HttpClient _http;

    public static HttpClientHandler CreateNoRedirectHandler() => new() { AllowAutoRedirect = false };

    public ManteqClient(string apiKey, string baseUrl = DefaultBaseUrl, string apiVersion = ApiVersion, HttpMessageHandler? handler = null, int maxRetries = 2, TimeSpan? timeout = null)
    {
        if (string.IsNullOrWhiteSpace(apiKey)) throw new ArgumentException("Manteq SDK requires an apiKey", nameof(apiKey));
        _apiKey = apiKey;
        _baseUrl = ValidateBaseUrl(baseUrl);
        _apiVersion = apiVersion;
        _maxRetries = Math.Clamp(maxRetries, 0, 3);
        var resolvedHandler = handler ?? CreateNoRedirectHandler();
        if (resolvedHandler is HttpClientHandler hch) hch.AllowAutoRedirect = false;
        else if (resolvedHandler is SocketsHttpHandler sh) sh.AllowAutoRedirect = false;
        _http = new HttpClient(resolvedHandler, disposeHandler: handler is null) { Timeout = timeout ?? TimeSpan.FromSeconds(30) };
    }

    public static ManteqClient WithCallerManagedHttpClient(string apiKey, HttpClient httpClient, string baseUrl = DefaultBaseUrl, string apiVersion = ApiVersion, int maxRetries = 2)
    {
        ArgumentNullException.ThrowIfNull(httpClient);
        return new ManteqClient(apiKey, baseUrl, apiVersion, httpClient, maxRetries);
    }

    private ManteqClient(string apiKey, string baseUrl, string apiVersion, HttpClient callerManagedHttpClient, int maxRetries)
    {
        if (string.IsNullOrWhiteSpace(apiKey)) throw new ArgumentException("Manteq SDK requires an apiKey", nameof(apiKey));
        _apiKey = apiKey;
        _baseUrl = ValidateBaseUrl(baseUrl);
        _apiVersion = apiVersion;
        _maxRetries = Math.Clamp(maxRetries, 0, 3);
        _http = callerManagedHttpClient;
    }

    private static TimeSpan? ParseRetryAfter(HttpResponseMessage res)
    {
        var ra = res.Headers.RetryAfter;
        if (ra is null) return null;
        if (ra.Delta is TimeSpan delta) return delta < TimeSpan.Zero ? TimeSpan.Zero : delta;
        if (ra.Date is DateTimeOffset date)
        {
            var wait = date - DateTimeOffset.UtcNow;
            return wait < TimeSpan.Zero ? TimeSpan.Zero : wait;
        }
        return null;
    }

    private static async Task<string> ReadBoundedAsync(HttpResponseMessage res, int status, CancellationToken cancellationToken)
    {
        if (res.Content.Headers.ContentLength is long len && len > MaxResponseBytes)
            throw new ManteqApiException(status > 0 ? status : 502, "response_too_large", $"Manteq API response exceeded {MaxResponseBytes} bytes");
        await using var stream = await res.Content.ReadAsStreamAsync(cancellationToken);
        using var ms = new MemoryStream();
        var buffer = new byte[8192];
        var total = 0;
        int read;
        while ((read = await stream.ReadAsync(buffer, cancellationToken)) > 0)
        {
            total += read;
            if (total > MaxResponseBytes)
                throw new ManteqApiException(status > 0 ? status : 502, "response_too_large", $"Manteq API response exceeded {MaxResponseBytes} bytes");
            ms.Write(buffer, 0, read);
        }
        return Encoding.UTF8.GetString(ms.ToArray());
    }

    private static ManteqApiException ParseApiError(int status, string raw, int? retryAfterSeconds)
    {
        string code = "api_error";
        string message = $"Manteq API error ({status})";
        string? param = null;
        string? requestId = null;
        if (!string.IsNullOrEmpty(raw))
        {
            try
            {
                using var doc = JsonDocument.Parse(raw);
                if (doc.RootElement.ValueKind == JsonValueKind.Object && doc.RootElement.TryGetProperty("error", out var err) && err.ValueKind == JsonValueKind.Object)
                {
                    if (err.TryGetProperty("code", out var c) && c.ValueKind == JsonValueKind.String && !string.IsNullOrEmpty(c.GetString())) code = c.GetString()!;
                    if (err.TryGetProperty("message", out var m) && m.ValueKind == JsonValueKind.String && !string.IsNullOrEmpty(m.GetString())) message = m.GetString()!;
                    if (err.TryGetProperty("param", out var p) && p.ValueKind == JsonValueKind.String) param = p.GetString();
                    if (err.TryGetProperty("request_id", out var r) && r.ValueKind == JsonValueKind.String) requestId = r.GetString();
                }
            }
            catch (JsonException)
            {
            }
        }
        return new ManteqApiException(status, code, message, param, requestId, retryAfterSeconds);
    }

    private static string ValidateBaseUrl(string raw)
    {
        var trimmed = raw.Trim();
        if (!Uri.TryCreate(trimmed, UriKind.Absolute, out var uri) || (uri.Scheme != "https" && uri.Scheme != "http") || string.IsNullOrEmpty(uri.Host))
            throw new ArgumentException("baseUrl must be a valid https URL", nameof(raw));
        if (!string.IsNullOrEmpty(uri.UserInfo) || !string.IsNullOrEmpty(uri.Query) || !string.IsNullOrEmpty(uri.Fragment))
            throw new ArgumentException("baseUrl must not contain credentials, query, or fragment", nameof(raw));
        var host = uri.Host.ToLowerInvariant();
        if (uri.Scheme == "http" && host != "localhost" && host != "127.0.0.1" && host != "::1")
            throw new ArgumentException("baseUrl must use https outside localhost", nameof(raw));
        return trimmed.TrimEnd('/');
    }

    private static string EncodeSegment(string value)
    {
        if (string.IsNullOrEmpty(value) || value == "." || value == "..")
            throw new ArgumentException("Invalid path parameter", nameof(value));
        return Uri.EscapeDataString(value);
    }

    private static string WithQuery(string path, IDictionary<string, string>? query)
    {
        if (query is null || query.Count == 0) return path;
        var pairs = query.Where(kv => !string.IsNullOrEmpty(kv.Value)).Select(kv => $"{Uri.EscapeDataString(kv.Key)}={Uri.EscapeDataString(kv.Value)}").ToArray();
        return pairs.Length == 0 ? path : $"{path}?{string.Join("&", pairs)}";
    }

    public async Task<JsonDocument> RequestAsync(HttpMethod method, string path, object? body = null, string? idempotencyKey = null, string? organizationId = null, CancellationToken cancellationToken = default)
    {
        var idem = method == HttpMethod.Post ? (string.IsNullOrEmpty(idempotencyKey) ? Guid.NewGuid().ToString() : idempotencyKey) : null;
        var serialized = method == HttpMethod.Post ? JsonSerializer.Serialize(body ?? new { }) : null;
        for (var attempt = 0; attempt <= _maxRetries; attempt++)
        {
            using var req = new HttpRequestMessage(method, $"{_baseUrl}/api/v1{path}");
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _apiKey);
            req.Headers.Add("Manteq-Version", _apiVersion);
            req.Headers.Add("Manteq-SDK", $"{SdkName}/{SdkVersion}");
            req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            if (!string.IsNullOrEmpty(organizationId)) req.Headers.Add("Manteq-Organization-Id", organizationId);
            if (serialized is not null)
            {
                req.Headers.Add("Idempotency-Key", idem!);
                req.Content = new StringContent(serialized, Encoding.UTF8, "application/json");
            }
            using var res = await _http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
            var status = (int)res.StatusCode;
            var retryAfter = ParseRetryAfter(res);
            if ((status == 429 || status >= 500) && attempt < _maxRetries && (retryAfter is null || retryAfter <= MaxRetryWait))
            {
                var wait = retryAfter ?? TimeSpan.FromMilliseconds(150 << attempt);
                await Task.Delay(wait, cancellationToken);
                continue;
            }
            if (status >= 300 && status < 400) throw new ManteqApiException(status, "redirect_not_allowed", $"Unexpected redirect ({status})");
            var raw = await ReadBoundedAsync(res, status, cancellationToken);
            if (status >= 400)
            {
                int? retryAfterSec = retryAfter is TimeSpan ra ? (int)Math.Ceiling(ra.TotalSeconds) : null;
                throw ParseApiError(status, raw, retryAfterSec);
            }
            try
            {
                return JsonDocument.Parse(string.IsNullOrEmpty(raw) ? "{}" : raw);
            }
            catch (JsonException)
            {
                throw new ManteqApiException(status, "invalid_response", "Manteq API returned invalid JSON");
            }
        }
        throw new ManteqApiException(500, "api_error", "Manteq API request exhausted retries");
    }

    public Task<JsonDocument> PostCheckoutsAsync(object? body = null, string? idempotencyKey = null, string? organizationId = null, CancellationToken cancellationToken = default)
        => RequestAsync(HttpMethod.Post, "/checkouts", body, idempotencyKey, organizationId, cancellationToken);

    public Task<JsonDocument> GetCheckoutsByIdAsync(string id, string? idempotencyKey = null, string? organizationId = null, CancellationToken cancellationToken = default)
        => RequestAsync(HttpMethod.Get, "/checkouts/" + EncodeSegment(id), null, idempotencyKey, organizationId, cancellationToken);

    public Task<JsonDocument> PostCheckoutsByIdPayAsync(string id, object? body = null, string? idempotencyKey = null, string? organizationId = null, CancellationToken cancellationToken = default)
        => RequestAsync(HttpMethod.Post, "/checkouts/" + EncodeSegment(id) + "/pay", body, idempotencyKey, organizationId, cancellationToken);

    public Task<JsonDocument> GetProductsAsync(string? idempotencyKey = null, string? organizationId = null, CancellationToken cancellationToken = default)
        => RequestAsync(HttpMethod.Get, "/products", null, idempotencyKey, organizationId, cancellationToken);

    public Task<JsonDocument> PostProductsAsync(object? body = null, string? idempotencyKey = null, string? organizationId = null, CancellationToken cancellationToken = default)
        => RequestAsync(HttpMethod.Post, "/products", body, idempotencyKey, organizationId, cancellationToken);

    public Task<JsonDocument> GetProductsByIdAsync(string id, string? idempotencyKey = null, string? organizationId = null, CancellationToken cancellationToken = default)
        => RequestAsync(HttpMethod.Get, "/products/" + EncodeSegment(id), null, idempotencyKey, organizationId, cancellationToken);

    public Task<JsonDocument> GetCouponsAsync(string? idempotencyKey = null, string? organizationId = null, CancellationToken cancellationToken = default)
        => RequestAsync(HttpMethod.Get, "/coupons", null, idempotencyKey, organizationId, cancellationToken);

    public Task<JsonDocument> PostCouponsAsync(object? body = null, string? idempotencyKey = null, string? organizationId = null, CancellationToken cancellationToken = default)
        => RequestAsync(HttpMethod.Post, "/coupons", body, idempotencyKey, organizationId, cancellationToken);

    public Task<JsonDocument> GetMetersAsync(string? idempotencyKey = null, string? organizationId = null, CancellationToken cancellationToken = default)
        => RequestAsync(HttpMethod.Get, "/meters", null, idempotencyKey, organizationId, cancellationToken);

    public Task<JsonDocument> PostMetersAsync(object? body = null, string? idempotencyKey = null, string? organizationId = null, CancellationToken cancellationToken = default)
        => RequestAsync(HttpMethod.Post, "/meters", body, idempotencyKey, organizationId, cancellationToken);

    public Task<JsonDocument> PostMeterEventsAsync(object? body = null, string? idempotencyKey = null, string? organizationId = null, CancellationToken cancellationToken = default)
        => RequestAsync(HttpMethod.Post, "/meter-events", body, idempotencyKey, organizationId, cancellationToken);

    public Task<JsonDocument> GetPricingTablesByIdAsync(string id, string? idempotencyKey = null, string? organizationId = null, CancellationToken cancellationToken = default)
        => RequestAsync(HttpMethod.Get, "/pricing-tables/" + EncodeSegment(id), null, idempotencyKey, organizationId, cancellationToken);

    public Task<JsonDocument> GetOrdersAsync(IDictionary<string, string>? query = null, string? idempotencyKey = null, string? organizationId = null, CancellationToken cancellationToken = default)
        => RequestAsync(HttpMethod.Get, WithQuery("/orders", query), null, idempotencyKey, organizationId, cancellationToken);

    public Task<JsonDocument> GetOrdersByIdAsync(string id, string? idempotencyKey = null, string? organizationId = null, CancellationToken cancellationToken = default)
        => RequestAsync(HttpMethod.Get, "/orders/" + EncodeSegment(id), null, idempotencyKey, organizationId, cancellationToken);

    public Task<JsonDocument> GetOrdersByIdRefundsAsync(string id, string? idempotencyKey = null, string? organizationId = null, CancellationToken cancellationToken = default)
        => RequestAsync(HttpMethod.Get, "/orders/" + EncodeSegment(id) + "/refunds", null, idempotencyKey, organizationId, cancellationToken);

    public Task<JsonDocument> PostOrdersByIdRefundsAsync(string id, object? body = null, string? idempotencyKey = null, string? organizationId = null, CancellationToken cancellationToken = default)
        => RequestAsync(HttpMethod.Post, "/orders/" + EncodeSegment(id) + "/refunds", body, idempotencyKey, organizationId, cancellationToken);

    public Task<JsonDocument> PostCustomerPortalSessionsAsync(object? body = null, string? idempotencyKey = null, string? organizationId = null, CancellationToken cancellationToken = default)
        => RequestAsync(HttpMethod.Post, "/customer-portal-sessions", body, idempotencyKey, organizationId, cancellationToken);

    public Task<JsonDocument> PostCustomersAsync(object? body = null, string? idempotencyKey = null, string? organizationId = null, CancellationToken cancellationToken = default)
        => RequestAsync(HttpMethod.Post, "/customers", body, idempotencyKey, organizationId, cancellationToken);

    public Task<JsonDocument> GetCustomersByIdAsync(string id, string? idempotencyKey = null, string? organizationId = null, CancellationToken cancellationToken = default)
        => RequestAsync(HttpMethod.Get, "/customers/" + EncodeSegment(id), null, idempotencyKey, organizationId, cancellationToken);

    public Task<JsonDocument> PostCustomersByIdAsync(string id, object? body = null, string? idempotencyKey = null, string? organizationId = null, CancellationToken cancellationToken = default)
        => RequestAsync(HttpMethod.Post, "/customers/" + EncodeSegment(id), body, idempotencyKey, organizationId, cancellationToken);

    public Task<JsonDocument> DeleteCustomersByIdAsync(string id, string? idempotencyKey = null, string? organizationId = null, CancellationToken cancellationToken = default)
        => RequestAsync(HttpMethod.Delete, "/customers/" + EncodeSegment(id), null, idempotencyKey, organizationId, cancellationToken);

    public Task<JsonDocument> GetCustomersByIdCreditsAsync(string id, string? idempotencyKey = null, string? organizationId = null, CancellationToken cancellationToken = default)
        => RequestAsync(HttpMethod.Get, "/customers/" + EncodeSegment(id) + "/credits", null, idempotencyKey, organizationId, cancellationToken);

    public Task<JsonDocument> PostCustomersByIdCreditsAsync(string id, object? body = null, string? idempotencyKey = null, string? organizationId = null, CancellationToken cancellationToken = default)
        => RequestAsync(HttpMethod.Post, "/customers/" + EncodeSegment(id) + "/credits", body, idempotencyKey, organizationId, cancellationToken);

    public Task<JsonDocument> GetCustomersByIdUnitCreditsAsync(string id, string? idempotencyKey = null, string? organizationId = null, CancellationToken cancellationToken = default)
        => RequestAsync(HttpMethod.Get, "/customers/" + EncodeSegment(id) + "/unit-credits", null, idempotencyKey, organizationId, cancellationToken);

    public Task<JsonDocument> PostCustomersByIdUnitCreditsAsync(string id, object? body = null, string? idempotencyKey = null, string? organizationId = null, CancellationToken cancellationToken = default)
        => RequestAsync(HttpMethod.Post, "/customers/" + EncodeSegment(id) + "/unit-credits", body, idempotencyKey, organizationId, cancellationToken);

    public Task<JsonDocument> GetCustomersByIdEntitlementsAsync(string id, string? idempotencyKey = null, string? organizationId = null, CancellationToken cancellationToken = default)
        => RequestAsync(HttpMethod.Get, "/customers/" + EncodeSegment(id) + "/entitlements", null, idempotencyKey, organizationId, cancellationToken);

    public Task<JsonDocument> GetEmbedOriginsAsync(string? idempotencyKey = null, string? organizationId = null, CancellationToken cancellationToken = default)
        => RequestAsync(HttpMethod.Get, "/embed/origins", null, idempotencyKey, organizationId, cancellationToken);

    public Task<JsonDocument> PostEmbedOriginsAsync(object? body = null, string? idempotencyKey = null, string? organizationId = null, CancellationToken cancellationToken = default)
        => RequestAsync(HttpMethod.Post, "/embed/origins", body, idempotencyKey, organizationId, cancellationToken);

    public Task<JsonDocument> PostEmbedOriginsByIdVerifyAsync(string id, object? body = null, string? idempotencyKey = null, string? organizationId = null, CancellationToken cancellationToken = default)
        => RequestAsync(HttpMethod.Post, "/embed/origins/" + EncodeSegment(id) + "/verify", body, idempotencyKey, organizationId, cancellationToken);

    public Task<JsonDocument> PostEmbedOriginsByIdRevokeAsync(string id, object? body = null, string? idempotencyKey = null, string? organizationId = null, CancellationToken cancellationToken = default)
        => RequestAsync(HttpMethod.Post, "/embed/origins/" + EncodeSegment(id) + "/revoke", body, idempotencyKey, organizationId, cancellationToken);

    public Task<JsonDocument> PostCheckoutsByIdEmbedSessionAsync(string id, object? body = null, string? idempotencyKey = null, string? organizationId = null, CancellationToken cancellationToken = default)
        => RequestAsync(HttpMethod.Post, "/checkouts/" + EncodeSegment(id) + "/embed-session", body, idempotencyKey, organizationId, cancellationToken);

    public Task<JsonDocument> GetEventsAsync(IDictionary<string, string>? query = null, string? idempotencyKey = null, string? organizationId = null, CancellationToken cancellationToken = default)
        => RequestAsync(HttpMethod.Get, WithQuery("/events", query), null, idempotencyKey, organizationId, cancellationToken);

    public Task<JsonDocument> GetEventsByIdAsync(string id, string? idempotencyKey = null, string? organizationId = null, CancellationToken cancellationToken = default)
        => RequestAsync(HttpMethod.Get, "/events/" + EncodeSegment(id), null, idempotencyKey, organizationId, cancellationToken);

    public Task<JsonDocument> PostEventsByIdRedeliverAsync(string id, object? body = null, string? idempotencyKey = null, string? organizationId = null, CancellationToken cancellationToken = default)
        => RequestAsync(HttpMethod.Post, "/events/" + EncodeSegment(id) + "/redeliver", body, idempotencyKey, organizationId, cancellationToken);

    public Task<JsonDocument> GetEventsSchemaAsync(string? idempotencyKey = null, string? organizationId = null, CancellationToken cancellationToken = default)
        => RequestAsync(HttpMethod.Get, "/events/schema", null, idempotencyKey, organizationId, cancellationToken);

    public Task<JsonDocument> GetLicensesAsync(IDictionary<string, string>? query = null, string? idempotencyKey = null, string? organizationId = null, CancellationToken cancellationToken = default)
        => RequestAsync(HttpMethod.Get, WithQuery("/licenses", query), null, idempotencyKey, organizationId, cancellationToken);

    public Task<JsonDocument> GetLicensesByIdAsync(string id, string? idempotencyKey = null, string? organizationId = null, CancellationToken cancellationToken = default)
        => RequestAsync(HttpMethod.Get, "/licenses/" + EncodeSegment(id), null, idempotencyKey, organizationId, cancellationToken);

    public Task<JsonDocument> PostLicensesByIdRevokeAsync(string id, object? body = null, string? idempotencyKey = null, string? organizationId = null, CancellationToken cancellationToken = default)
        => RequestAsync(HttpMethod.Post, "/licenses/" + EncodeSegment(id) + "/revoke", body, idempotencyKey, organizationId, cancellationToken);

    public Task<JsonDocument> PostLicensesByIdRestoreAsync(string id, object? body = null, string? idempotencyKey = null, string? organizationId = null, CancellationToken cancellationToken = default)
        => RequestAsync(HttpMethod.Post, "/licenses/" + EncodeSegment(id) + "/restore", body, idempotencyKey, organizationId, cancellationToken);

    public Task<JsonDocument> PostLicensesValidateAsync(object? body = null, string? idempotencyKey = null, string? organizationId = null, CancellationToken cancellationToken = default)
        => RequestAsync(HttpMethod.Post, "/licenses/validate", body, idempotencyKey, organizationId, cancellationToken);

    public Task<JsonDocument> PostLicensesActivateAsync(object? body = null, string? idempotencyKey = null, string? organizationId = null, CancellationToken cancellationToken = default)
        => RequestAsync(HttpMethod.Post, "/licenses/activate", body, idempotencyKey, organizationId, cancellationToken);

    public Task<JsonDocument> PostLicensesDeactivateAsync(object? body = null, string? idempotencyKey = null, string? organizationId = null, CancellationToken cancellationToken = default)
        => RequestAsync(HttpMethod.Post, "/licenses/deactivate", body, idempotencyKey, organizationId, cancellationToken);

    public Task<JsonDocument> GetFeaturesAsync(string? idempotencyKey = null, string? organizationId = null, CancellationToken cancellationToken = default)
        => RequestAsync(HttpMethod.Get, "/features", null, idempotencyKey, organizationId, cancellationToken);

    public Task<JsonDocument> PostFeaturesAsync(object? body = null, string? idempotencyKey = null, string? organizationId = null, CancellationToken cancellationToken = default)
        => RequestAsync(HttpMethod.Post, "/features", body, idempotencyKey, organizationId, cancellationToken);

    public Task<JsonDocument> PostEntitlementsCheckAsync(object? body = null, string? idempotencyKey = null, string? organizationId = null, CancellationToken cancellationToken = default)
        => RequestAsync(HttpMethod.Post, "/entitlements/check", body, idempotencyKey, organizationId, cancellationToken);

    public Task<JsonDocument> PostEntitlementsOverridesAsync(object? body = null, string? idempotencyKey = null, string? organizationId = null, CancellationToken cancellationToken = default)
        => RequestAsync(HttpMethod.Post, "/entitlements/overrides", body, idempotencyKey, organizationId, cancellationToken);

    public Task<JsonDocument> GetSubscriptionsAsync(IDictionary<string, string>? query = null, string? idempotencyKey = null, string? organizationId = null, CancellationToken cancellationToken = default)
        => RequestAsync(HttpMethod.Get, WithQuery("/subscriptions", query), null, idempotencyKey, organizationId, cancellationToken);

    public Task<JsonDocument> GetSubscriptionsByIdAsync(string id, string? idempotencyKey = null, string? organizationId = null, CancellationToken cancellationToken = default)
        => RequestAsync(HttpMethod.Get, "/subscriptions/" + EncodeSegment(id), null, idempotencyKey, organizationId, cancellationToken);

    public Task<JsonDocument> PostSubscriptionsByIdCancelAsync(string id, object? body = null, string? idempotencyKey = null, string? organizationId = null, CancellationToken cancellationToken = default)
        => RequestAsync(HttpMethod.Post, "/subscriptions/" + EncodeSegment(id) + "/cancel", body, idempotencyKey, organizationId, cancellationToken);

    public Task<JsonDocument> PostSubscriptionsByIdResumeAsync(string id, object? body = null, string? idempotencyKey = null, string? organizationId = null, CancellationToken cancellationToken = default)
        => RequestAsync(HttpMethod.Post, "/subscriptions/" + EncodeSegment(id) + "/resume", body, idempotencyKey, organizationId, cancellationToken);

    public Task<JsonDocument> PostSubscriptionsByIdPauseAsync(string id, object? body = null, string? idempotencyKey = null, string? organizationId = null, CancellationToken cancellationToken = default)
        => RequestAsync(HttpMethod.Post, "/subscriptions/" + EncodeSegment(id) + "/pause", body, idempotencyKey, organizationId, cancellationToken);

    public Task<JsonDocument> PostSubscriptionsByIdUnpauseAsync(string id, object? body = null, string? idempotencyKey = null, string? organizationId = null, CancellationToken cancellationToken = default)
        => RequestAsync(HttpMethod.Post, "/subscriptions/" + EncodeSegment(id) + "/unpause", body, idempotencyKey, organizationId, cancellationToken);

    public Task<JsonDocument> PostSubscriptionsByIdChangePreviewAsync(string id, object? body = null, string? idempotencyKey = null, string? organizationId = null, CancellationToken cancellationToken = default)
        => RequestAsync(HttpMethod.Post, "/subscriptions/" + EncodeSegment(id) + "/change-preview", body, idempotencyKey, organizationId, cancellationToken);

    public Task<JsonDocument> PostSubscriptionsByIdChangeAsync(string id, object? body = null, string? idempotencyKey = null, string? organizationId = null, CancellationToken cancellationToken = default)
        => RequestAsync(HttpMethod.Post, "/subscriptions/" + EncodeSegment(id) + "/change", body, idempotencyKey, organizationId, cancellationToken);

    public Task<JsonDocument> PostSubscriptionsByIdPaymentMethodUpdateSessionAsync(string id, object? body = null, string? idempotencyKey = null, string? organizationId = null, CancellationToken cancellationToken = default)
        => RequestAsync(HttpMethod.Post, "/subscriptions/" + EncodeSegment(id) + "/payment-method-update-session", body, idempotencyKey, organizationId, cancellationToken);

    public Task<JsonDocument> GetSubscriptionsByIdInvoicesAsync(string id, string? idempotencyKey = null, string? organizationId = null, CancellationToken cancellationToken = default)
        => RequestAsync(HttpMethod.Get, "/subscriptions/" + EncodeSegment(id) + "/invoices", null, idempotencyKey, organizationId, cancellationToken);

    public Task<JsonDocument> GetSubscriptionsByIdSeatsAsync(string id, IDictionary<string, string>? query = null, string? idempotencyKey = null, string? organizationId = null, CancellationToken cancellationToken = default)
        => RequestAsync(HttpMethod.Get, WithQuery("/subscriptions/" + EncodeSegment(id) + "/seats", query), null, idempotencyKey, organizationId, cancellationToken);

    public Task<JsonDocument> PostSubscriptionsByIdSeatsAsync(string id, object? body = null, string? idempotencyKey = null, string? organizationId = null, CancellationToken cancellationToken = default)
        => RequestAsync(HttpMethod.Post, "/subscriptions/" + EncodeSegment(id) + "/seats", body, idempotencyKey, organizationId, cancellationToken);

    public Task<JsonDocument> DeleteSubscriptionsByIdSeatsBySeatIdAsync(string id, string seatId, string? idempotencyKey = null, string? organizationId = null, CancellationToken cancellationToken = default)
        => RequestAsync(HttpMethod.Delete, "/subscriptions/" + EncodeSegment(id) + "/seats/" + EncodeSegment(seatId), null, idempotencyKey, organizationId, cancellationToken);

    public Task<JsonDocument> GetInvoicesByIdAsync(string id, string? idempotencyKey = null, string? organizationId = null, CancellationToken cancellationToken = default)
        => RequestAsync(HttpMethod.Get, "/invoices/" + EncodeSegment(id), null, idempotencyKey, organizationId, cancellationToken);

    public Task<JsonDocument> GetOrganizationsAsync(IDictionary<string, string>? query = null, string? idempotencyKey = null, string? organizationId = null, CancellationToken cancellationToken = default)
        => RequestAsync(HttpMethod.Get, WithQuery("/organizations", query), null, idempotencyKey, organizationId, cancellationToken);

    public Task<JsonDocument> PostOrganizationsAsync(object? body = null, string? idempotencyKey = null, string? organizationId = null, CancellationToken cancellationToken = default)
        => RequestAsync(HttpMethod.Post, "/organizations", body, idempotencyKey, organizationId, cancellationToken);

    public Task<JsonDocument> GetOrganizationsByIdAsync(string id, string? idempotencyKey = null, string? organizationId = null, CancellationToken cancellationToken = default)
        => RequestAsync(HttpMethod.Get, "/organizations/" + EncodeSegment(id), null, idempotencyKey, organizationId, cancellationToken);

    public Task<JsonDocument> PostOrganizationsByIdClaimLinkAsync(string id, object? body = null, string? idempotencyKey = null, string? organizationId = null, CancellationToken cancellationToken = default)
        => RequestAsync(HttpMethod.Post, "/organizations/" + EncodeSegment(id) + "/claim-link", body, idempotencyKey, organizationId, cancellationToken);

    public Task<JsonDocument> PostOnboardingSessionsAsync(object? body = null, string? idempotencyKey = null, string? organizationId = null, CancellationToken cancellationToken = default)
        => RequestAsync(HttpMethod.Post, "/onboarding-sessions", body, idempotencyKey, organizationId, cancellationToken);

    public Task<JsonDocument> GetVerificationAsync(string? idempotencyKey = null, string? organizationId = null, CancellationToken cancellationToken = default)
        => RequestAsync(HttpMethod.Get, "/verification", null, idempotencyKey, organizationId, cancellationToken);

    public Task<JsonDocument> PostVerificationProfileAsync(object? body = null, string? idempotencyKey = null, string? organizationId = null, CancellationToken cancellationToken = default)
        => RequestAsync(HttpMethod.Post, "/verification/profile", body, idempotencyKey, organizationId, cancellationToken);

    public Task<JsonDocument> GetPayoutsAsync(string? idempotencyKey = null, string? organizationId = null, CancellationToken cancellationToken = default)
        => RequestAsync(HttpMethod.Get, "/payouts", null, idempotencyKey, organizationId, cancellationToken);

    public Task<JsonDocument> GetPayoutAccountAsync(string? idempotencyKey = null, string? organizationId = null, CancellationToken cancellationToken = default)
        => RequestAsync(HttpMethod.Get, "/payout-account", null, idempotencyKey, organizationId, cancellationToken);

    public Task<JsonDocument> GetLegalAsync(string? idempotencyKey = null, string? organizationId = null, CancellationToken cancellationToken = default)
        => RequestAsync(HttpMethod.Get, "/legal", null, idempotencyKey, organizationId, cancellationToken);

    public Task<JsonDocument> GetVersionsAsync(string? idempotencyKey = null, string? organizationId = null, CancellationToken cancellationToken = default)
        => RequestAsync(HttpMethod.Get, "/versions", null, idempotencyKey, organizationId, cancellationToken);
}
