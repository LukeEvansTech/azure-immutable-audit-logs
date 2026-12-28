using System.Net;
using System.Net.Http.Json;
using AuditLogDemo.Services;
using Microsoft.ApplicationInsights.DataContracts;
using Microsoft.AspNetCore.TestHost;

internal static class EventChecks
{
    private static readonly List<EventTelemetry> Events = [];

    public static void Configure(WebApplicationBuilder builder)
    {
        builder.WebHost.UseTestServer();
        builder.Services.AddSingleton(new TelemetryService(Events.Add, () => { }));
    }

    public static async Task RunAsync(WebApplication app)
    {
        await using var host = app;
        await host.StartAsync();
        using var client = host.GetTestClient();
        client.BaseAddress = new UriBuilder(client.BaseAddress!) { Scheme = Uri.UriSchemeHttps, Port = -1 }.Uri;

        await CheckCategoriesAsync(client, "audit", "Login", "Logout");
        await CheckCategoriesAsync(client, "security", "AuthDenied", "InternalError");

        foreach (var signedIn in new[] { false, true })
        {
            client.DefaultRequestHeaders.Remove("X-MS-CLIENT-PRINCIPAL-NAME");
            if (signedIn)
                client.DefaultRequestHeaders.Add("X-MS-CLIENT-PRINCIPAL-NAME", "principal");

            await CheckEventAsync(client, signedIn, "audit", "Login", "AuditEvent", "SecurityEvent");
            await CheckEventAsync(client, signedIn, "security", "AuthDenied", "SecurityEvent", "AuditEvent");
        }

        await host.StopAsync();
        Console.WriteLine("Event categories and properties verified.");
    }

    private static async Task CheckCategoriesAsync(HttpClient client, string route, string eventType, string otherType)
    {
        var path = $"/api/events/{route}";
        Events.Clear();
        using var response = await client.PostAsJsonAsync(path, new
        {
            eventType = eventType.ToLowerInvariant(),
            severity = " hIgH ",
            outcome = "BLOCKED"
        });
        response.EnsureSuccessStatusCode();

        var evt = Events.Single();
        if (evt.Name != eventType || evt.Properties["Severity"] != "High" || evt.Properties["Outcome"] != "Blocked")
            throw new InvalidOperationException($"Unexpected category names for {route}.");

        async Task RejectAsync(string type, string severity, string outcome)
        {
            Events.Clear();
            using var rejected = await client.PostAsJsonAsync(path, new { eventType = type, severity, outcome });
            if (rejected.StatusCode != HttpStatusCode.BadRequest || Events.Count != 0)
                throw new InvalidOperationException(
                    $"Expected 400 and no event for {route} ({type}, {severity}, {outcome}). " +
                    $"Received {(int)rejected.StatusCode}, event count {Events.Count}.");
        }

        foreach (var invalid in new[] { "Unknown", "999", "-1", "0", "+1" })
        {
            await RejectAsync(invalid, "Medium", "Succeeded");
            await RejectAsync(eventType, invalid, "Succeeded");
            await RejectAsync(eventType, "Medium", invalid);
        }

        // Each pair combines to a defined value, so a membership check alone would pass.
        await RejectAsync($"{eventType}, {otherType}", "Medium", "Succeeded");
        await RejectAsync(eventType, "Low, Medium", "Succeeded");
        await RejectAsync(eventType, "Medium", "Succeeded, Blocked");
    }

    private static async Task CheckEventAsync(HttpClient client, bool signedIn, string route,
        string eventType, string category, string otherCategory)
    {
        var custom = new Dictionary<string, string>();
        foreach (var key in new[] { "UserId", "Severity", "Outcome", category, otherCategory, "Path", "Method", "StatusCode" })
            custom[key] = "custom-value";

        Events.Clear();
        using var response = await client.PostAsJsonAsync($"/api/events/{route}", new
        {
            eventType,
            severity = "Medium",
            outcome = "Succeeded",
            path = "/sample",
            method = "PUT",
            statusCode = "202",
            properties = custom
        });
        response.EnsureSuccessStatusCode();

        var props = Events.Single().Properties;
        void Expect(string key, string? expected)
        {
            var present = props.TryGetValue(key, out var value);
            if (expected is null ? present : !present || value != expected)
                throw new InvalidOperationException($"Unexpected {key} for {route} (signed in = {signedIn}).");
        }

        Expect("UserId", signedIn ? "principal" : null);
        Expect(category, "true");
        Expect(otherCategory, null);
        Expect("Severity", "Medium");
        Expect("Outcome", "Succeeded");
        Expect("Path", "/sample");
        Expect("Method", "PUT");
        Expect("StatusCode", "202");
        foreach (var (key, value) in custom)
            Expect("custom." + key, value);
    }
}
