// Runs the billing contract against a Manteq sandbox: dotnet run --project tests/BillingContract -- <base-url>
using System.Text.Json;
using Manteq;

var m = new ManteqClient("mq_test_dotnet", args[0], maxRetries: 0);
var billing = new Billing(m);
Dictionary<string, object?> Pay(string email) => new() { ["customer_email"] = email, ["customer_name"] = "Mona", ["buyer_terms_accepted"] = true, ["card_number"] = "4242424242424242" };
object Seat(SeatSync s) => new Dictionary<string, object> { ["changed"] = s.Changed, ["skipped"] = s.Skipped };

var mona = new BillingSubject("user", "cs_user_1", "mona@example.com", "Mona");
var output = new Dictionary<string, object?> { ["before"] = await billing.CanAsync(mona, "exports") };
var checkout = await billing.CheckoutAsync(mona, new Dictionary<string, object?> { ["price_id"] = "price_pro" });
using (var paid = await m.PostCheckoutsByIdPayAsync(checkout.GetProperty("id").GetString()!, Pay("mona@example.com")))
    output["paid"] = paid.RootElement.GetProperty("status").GetString();
output["after"] = await billing.CanAsync(mona, "exports");
output["customer"] = await billing.EnsureCustomerAsync(mona);
await billing.RecordUsageAsync(mona, "api_calls", 2, "req_1");
await billing.RecordUsageAsync(mona, "api_calls", 2, "req_1");
output["portal"] = (await billing.PortalAsync(mona)).GetProperty("url").GetString();
output["renamed"] = (await billing.SyncProfileAsync(mona with { Name = "Mona Adel" })).GetProperty("name").GetString();
output["unknown_org_seat"] = Seat(await billing.SyncSeatAsync(new BillingSubject("organization", "org_none", "o@example.com"), "cs_user_2", "add"));

var acme = new BillingSubject("organization", "cs_org_1", "billing@acme.example", "Acme");
var team = await billing.CheckoutAsync(acme, new Dictionary<string, object?> { ["price_id"] = "price_team", ["quantity"] = 1 });
using (await m.PostCheckoutsByIdPayAsync(team.GetProperty("id").GetString()!, Pay(acme.Email))) { }
output["team_subscriptions"] = (await billing.SubscriptionsAsync(acme)).GetProperty("data").EnumerateArray().Select(s => s.GetProperty("status").GetString()).ToList();
output["seat_add"] = Seat(await billing.SyncSeatAsync(acme, "Cs_User_2", "add"));
output["seat_repeat"] = Seat(await billing.SyncSeatAsync(acme, "cs_user_2", "add"));
output["seat_remove"] = Seat(await billing.SyncSeatAsync(acme, "cs_user_2", "remove"));
Console.WriteLine(JsonSerializer.Serialize(output));
