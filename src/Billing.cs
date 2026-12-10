using System.Text.Json;

namespace Manteq;

/// <summary>Who pays: a user or an organization from your auth provider, keyed by the provider's stable id.
/// Build one only from an identity the provider verified on the server, never from client input.</summary>
public sealed record BillingSubject(string Kind, string Id, string Email, string? Name = null);

/// <summary>The subscriptions a SyncSeat call changed, and those it skipped because they have no seats.</summary>
public sealed record SeatSync(List<string> Changed, List<string> Skipped);

/// <summary>The provider-neutral billing contract shared by every Manteq SDK.</summary>
public sealed class Billing
{
    private static readonly HashSet<string> LiveStatuses = new() { "active", "trialing", "past_due" };
    private readonly ManteqClient _client;
    private readonly Func<string, string, string> _reference;

    public static string DefaultReference(string kind, string id) => kind == "organization" ? $"org:{id}" : id;

    public Billing(ManteqClient client, Func<string, string, string>? reference = null)
    {
        _client = client;
        _reference = reference ?? DefaultReference;
    }

    public string Reference(BillingSubject s) => _reference(s.Kind, s.Id);

    private static void Check(BillingSubject s)
    {
        if ((s.Kind != "user" && s.Kind != "organization") || string.IsNullOrWhiteSpace(s.Id) || !s.Email.Contains('@'))
            throw new ArgumentException("A billing subject needs a kind, a provider id and an email.");
    }

    private static async Task<JsonElement> Root(Task<JsonDocument> request)
    {
        using var doc = await request.ConfigureAwait(false);
        return doc.RootElement.Clone();
    }

    private static string Text(JsonElement e, string key) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString()! : "";

    public Task<JsonElement> EnsureCustomerAsync(BillingSubject s, CancellationToken ct = default)
    {
        Check(s);
        var r = Reference(s);
        var body = new Dictionary<string, object?> { ["external_reference"] = r, ["email"] = s.Email, ["name"] = s.Name };
        return Root(_client.PostCustomersAsync(body, $"customer:{r}:{s.Email}", cancellationToken: ct));
    }

    /// <summary>Pushes a profile change from the auth provider, creating the customer if needed.</summary>
    public async Task<JsonElement> SyncProfileAsync(BillingSubject s, CancellationToken ct = default)
    {
        Check(s);
        try
        {
            return await Root(_client.PostCustomersByIdAsync(Reference(s), new Dictionary<string, object?> { ["email"] = s.Email, ["name"] = s.Name }, cancellationToken: ct)).ConfigureAwait(false);
        }
        catch (ManteqApiException e) when (e.Status == 404)
        {
            return await EnsureCustomerAsync(s, ct).ConfigureAwait(false);
        }
    }

    /// <summary>Hosted checkout. Grant access from verified webhooks or CanAsync, never the success redirect.</summary>
    public async Task<JsonElement> CheckoutAsync(BillingSubject s, IDictionary<string, object?> parameters, CancellationToken ct = default)
    {
        var customer = await EnsureCustomerAsync(s, ct).ConfigureAwait(false);
        var body = new Dictionary<string, object?>(parameters) { ["customer_email"] = Text(customer, "email"), ["customer_reference"] = Reference(s) };
        return await Root(_client.PostCheckoutsAsync(body, cancellationToken: ct)).ConfigureAwait(false);
    }

    public async Task<JsonElement> PortalAsync(BillingSubject s, string? returnUrl = null, CancellationToken ct = default)
    {
        var customer = await EnsureCustomerAsync(s, ct).ConfigureAwait(false);
        var body = new Dictionary<string, object?> { ["customer_id"] = Text(customer, "id") };
        if (returnUrl is not null) body["return_url"] = returnUrl;
        return await Root(_client.PostCustomerPortalSessionsAsync(body, cancellationToken: ct)).ConfigureAwait(false);
    }

    public async Task<JsonElement> SubscriptionsAsync(BillingSubject s, int? limit = null, CancellationToken ct = default)
    {
        var customer = await EnsureCustomerAsync(s, ct).ConfigureAwait(false);
        var query = new Dictionary<string, string> { ["customer_id"] = Text(customer, "id") };
        if (limit is not null) query["limit"] = limit.Value.ToString(System.Globalization.CultureInfo.InvariantCulture);
        return await Root(_client.GetSubscriptionsAsync(query, cancellationToken: ct)).ConfigureAwait(false);
    }

    public Task<JsonElement> EntitlementsAsync(BillingSubject s, CancellationToken ct = default) =>
        Root(_client.GetCustomersByIdEntitlementsAsync(Reference(s), cancellationToken: ct));

    /// <summary>True only when Manteq confirms access. Errors and outages deny.</summary>
    public async Task<bool> CanAsync(BillingSubject s, string feature, CancellationToken ct = default)
    {
        try
        {
            var r = await Root(_client.PostEntitlementsCheckAsync(new Dictionary<string, object?> { ["customer_reference"] = Reference(s), ["feature"] = feature }, cancellationToken: ct)).ConfigureAwait(false);
            return r.TryGetProperty("allowed", out var allowed) && allowed.ValueKind == JsonValueKind.True;
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            return false;
        }
    }

    /// <summary>Records usage once per event id. Reuse the same id on retries.</summary>
    public async Task<JsonElement> RecordUsageAsync(BillingSubject s, string meter, double quantity, string eventId, CancellationToken ct = default)
    {
        var customer = await EnsureCustomerAsync(s, ct).ConfigureAwait(false);
        var customerId = Text(customer, "id");
        var scoped = $"{customerId}:{eventId}";
        var ev = new Dictionary<string, object?> { ["meter"] = meter, ["event_id"] = scoped, ["customer_id"] = customerId, ["quantity"] = quantity };
        return await Root(_client.PostMeterEventsAsync(new Dictionary<string, object?> { ["events"] = new[] { ev } }, $"usage:{scoped}", cancellationToken: ct)).ConfigureAwait(false);
    }

    /// <summary>Adds ("add") or releases ("remove") a member's seat on the organization's live subscriptions that
    /// have seats. Safe to repeat. Pass the provider's member id.</summary>
    public async Task<SeatSync> SyncSeatAsync(BillingSubject organization, string member, string action, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(member)) throw new ArgumentException("A seat needs the member's provider id.");
        if (action != "add" && action != "remove") throw new ArgumentException("action must be add or remove.");
        var result = new SeatSync(new List<string>(), new List<string>());
        JsonElement customer;
        try
        {
            customer = await Root(_client.GetCustomersByIdAsync(Reference(organization), cancellationToken: ct)).ConfigureAwait(false);
        }
        catch (ManteqApiException e) when (e.Status == 404)
        {
            return result;
        }
        var who = member.Trim().ToLowerInvariant(); // the API stores assignees trimmed and lowercased
        var subs = await Root(_client.GetSubscriptionsAsync(new Dictionary<string, string> { ["customer_id"] = Text(customer, "id"), ["limit"] = "100" }, cancellationToken: ct)).ConfigureAwait(false);
        if (!subs.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Array) return result;
        foreach (var sub in data.EnumerateArray())
        {
            var id = Text(sub, "id");
            if (!LiveStatuses.Contains(Text(sub, "status"))) continue;
            JsonElement seats;
            try
            {
                seats = await Root(_client.GetSubscriptionsByIdSeatsAsync(id, new Dictionary<string, string> { ["assignee"] = member }, cancellationToken: ct)).ConfigureAwait(false);
            }
            catch (ManteqApiException e) when (e.Status is 400 or 404 or 409)
            {
                result.Skipped.Add(id);
                continue;
            }
            if (!seats.TryGetProperty("limit", out var limit) || limit.ValueKind != JsonValueKind.Number || limit.GetDouble() == 0)
            {
                result.Skipped.Add(id);
                continue;
            }
            var held = new List<string>();
            if (seats.TryGetProperty("data", out var list) && list.ValueKind == JsonValueKind.Array)
            {
                foreach (var seat in list.EnumerateArray())
                {
                    var released = seat.TryGetProperty("released_at", out var r) && r.ValueKind != JsonValueKind.Null;
                    if (Text(seat, "assignee") == who && !released) held.Add(Text(seat, "id"));
                }
            }
            if (action == "add" && held.Count == 0)
            {
                using var _ = await _client.PostSubscriptionsByIdSeatsAsync(id, new Dictionary<string, object?> { ["assignee"] = member }, $"seat:{id}:{member}:add", cancellationToken: ct).ConfigureAwait(false);
                result.Changed.Add(id);
            }
            if (action == "remove" && held.Count > 0)
            {
                foreach (var seatId in held)
                {
                    using var _ = await _client.DeleteSubscriptionsByIdSeatsBySeatIdAsync(id, seatId, cancellationToken: ct).ConfigureAwait(false);
                }
                result.Changed.Add(id);
            }
        }
        return result;
    }
}
