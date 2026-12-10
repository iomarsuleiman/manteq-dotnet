using Manteq;

var client = new ManteqClient(Environment.GetEnvironmentVariable("MANTEQ_API_KEY")!);
var checkout = await client.PostCheckoutsAsync(new
{
    mode = "subscription",
    amount = 19900,
    currency = "EGP",
    description = "Pro monthly plan",
    recurring = new { interval = "month", interval_count = 1 },
});
Console.WriteLine(checkout.RootElement.GetProperty("url").GetString());
var ok = ManteqWebhooks.Verify("{\"type\":\"subscription.activated\"}", "msg_1", DateTimeOffset.UtcNow.ToUnixTimeSeconds().ToString(), "v1,sig", Environment.GetEnvironmentVariable("MANTEQ_WEBHOOK_SECRET")!);
Console.WriteLine($"Webhook valid: {ok}");
