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

        foreach (var signedIn in new[] { false, true })
        {
            client.DefaultRequestHeaders.Remove("X-MS-CLIENT-PRINCIPAL-NAME");
            if (signedIn)
                client.DefaultRequestHeaders.Add("X-MS-CLIENT-PRINCIPAL-NAME", "principal");

            await CheckEventAsync(client, signedIn, "audit", "Login", "AuditEvent", "SecurityEvent");
            await CheckEventAsync(client, signedIn, "security", "AuthDenied", "SecurityEvent", "AuditEvent");
        }

        await host.StopAsync();
        Console.WriteLine("Event properties verified.");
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
