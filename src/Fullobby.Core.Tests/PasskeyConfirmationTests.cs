using System.Net;
using System.Text;
using System.Text.Json;
using Fullobby.Core.Api;

namespace Fullobby.Core.Tests;

/// <summary>
/// An account with a passkey has a few calls held (<c>403 passkey_required</c>) until the passkey
/// is presented. The app can't show that prompt, so it gets a single-use link, opens it in the
/// browser, waits for the confirmation and sends the call again.
/// </summary>
public sealed class PasskeyConfirmationTests
{
    /// <summary>Answers each request from a script and records what was asked.</summary>
    private sealed class ScriptedHandler(Func<HttpRequestMessage, string?, (HttpStatusCode, string)> answer)
        : HttpMessageHandler
    {
        public List<string> Calls { get; } = [];
        public string? HandoffBody { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken ct)
        {
            var path = request.RequestUri?.AbsolutePath ?? "";
            var body = request.Content is null ? null : await request.Content.ReadAsStringAsync(ct);
            Calls.Add($"{request.Method.Method} {path}");
            if (path == "/api/auth/passkeys/handoff")
            {
                HandoffBody = body;
            }
            var (status, json) = answer(request, body);
            return new HttpResponseMessage(status)
            {
                Content = new StringContent(json, Encoding.UTF8, "application/json"),
            };
        }
    }

    private const string Held = """{"error":"Confirm with your passkey to do this.","code":"passkey_required"}""";
    private const string Link = """{"ticket":"t1","url":"https://app.fullobby.com/auth/passkey#confirm.t1","expires_in":300}""";

    private static PasskeyConfirmation Confirmation(SeedingApiClient client) =>
        new(client) { PollInterval = TimeSpan.FromMilliseconds(1) };

    [Fact]
    public async Task ACallThatIsNotHeld_RunsOnce_AndOpensNothing()
    {
        var handler = new ScriptedHandler((_, _) => (HttpStatusCode.OK, """{"api_key":"k1"}"""));
        var client = new SeedingApiClient(new HttpClient(handler));
        var opened = new List<string>();

        var key = await Confirmation(client).RunAsync(
            HttpMethod.Post, "/api/auth/rotate-api-key",
            () => client.RotateApiKeyAsync(),
            url => { opened.Add(url); return true; });

        Assert.Equal("k1", key);
        Assert.Empty(opened);
        Assert.Equal(new[] { "POST /api/auth/rotate-api-key" }, handler.Calls);
    }

    [Fact]
    public async Task AHeldCall_IsConfirmedInTheBrowser_ThenSentAgain()
    {
        var rotations = 0;
        var polls = 0;
        var handler = new ScriptedHandler((request, _) =>
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path == "/api/auth/rotate-api-key")
            {
                rotations++;
                return rotations == 1
                    ? (HttpStatusCode.Forbidden, Held)
                    : (HttpStatusCode.OK, """{"api_key":"k2"}""");
            }
            if (path == "/api/auth/passkeys/handoff")
            {
                return (HttpStatusCode.OK, Link);
            }
            polls++;
            return (HttpStatusCode.OK, polls < 3 ? """{"state":"waiting"}""" : """{"state":"confirmed"}""");
        });
        var client = new SeedingApiClient(new HttpClient(handler));
        var opened = new List<string>();

        var key = await Confirmation(client).RunAsync(
            HttpMethod.Post, "/api/auth/rotate-api-key",
            () => client.RotateApiKeyAsync(),
            url => { opened.Add(url); return true; });

        Assert.Equal("k2", key);
        Assert.Equal(new[] { "https://app.fullobby.com/auth/passkey#confirm.t1" }, opened);
        Assert.Equal(3, polls);
        Assert.Equal("POST /api/auth/rotate-api-key", handler.Calls[0]);
        Assert.Equal("POST /api/auth/passkeys/handoff", handler.Calls[1]);
        Assert.Equal("GET /api/auth/passkeys/handoff/t1", handler.Calls[2]);
        Assert.Equal("POST /api/auth/rotate-api-key", handler.Calls[^1]);

        // The link is asked for the very call that was held.
        Assert.NotNull(handler.HandoffBody);
        using var doc = JsonDocument.Parse(handler.HandoffBody!);
        Assert.Equal("POST", doc.RootElement.GetProperty("method").GetString());
        Assert.Equal("/api/auth/rotate-api-key", doc.RootElement.GetProperty("path").GetString());
    }

    [Fact]
    public async Task ALinkThatExpires_FailsWithAMessageToShow_AndTheCallIsNotSentAgain()
    {
        var deletions = 0;
        var handler = new ScriptedHandler((request, _) =>
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path == "/api/auth/account")
            {
                deletions++;
                return (HttpStatusCode.Forbidden, Held);
            }
            return path == "/api/auth/passkeys/handoff"
                ? (HttpStatusCode.OK, Link)
                : (HttpStatusCode.OK, """{"state":"expired"}""");
        });
        var client = new SeedingApiClient(new HttpClient(handler));

        var e = await Assert.ThrowsAsync<ApiException>(() => Confirmation(client).RunVoidAsync(
            HttpMethod.Delete, "/api/auth/account",
            () => client.DeleteAccountAsync(),
            _ => true));

        Assert.Equal(PasskeyConfirmation.NotConfirmed, e.Code);
        Assert.Equal(1, deletions);
    }

    [Fact]
    public async Task ALinkThisAppWontOpen_IsRefused_BeforeTheBrowser()
    {
        var handler = new ScriptedHandler((request, _) =>
            request.RequestUri!.AbsolutePath == "/api/auth/passkeys/handoff"
                ? (HttpStatusCode.OK, """{"ticket":"t1","url":"https://fullobby.com.evil.example/auth/passkey#confirm.t1","expires_in":300}""")
                : (HttpStatusCode.Forbidden, Held));
        var client = new SeedingApiClient(new HttpClient(handler));
        var opened = new List<string>();

        var e = await Assert.ThrowsAsync<ApiException>(() => Confirmation(client).RunVoidAsync(
            HttpMethod.Delete, "/api/auth/account",
            () => client.DeleteAccountAsync(),
            url => { opened.Add(url); return true; }));

        Assert.Equal(PasskeyConfirmation.NotConfirmed, e.Code);
        Assert.Empty(opened);
    }

    [Fact]
    public async Task AnyOtherRefusal_IsNotTakenForThePasskeys()
    {
        var handler = new ScriptedHandler((_, _) =>
            (HttpStatusCode.Forbidden, """{"error":"Forbidden","code":"forbidden"}"""));
        var client = new SeedingApiClient(new HttpClient(handler));

        var e = await Assert.ThrowsAsync<ApiException>(() => Confirmation(client).RunVoidAsync(
            HttpMethod.Delete, "/api/auth/account",
            () => client.DeleteAccountAsync(),
            _ => true));

        Assert.Equal("forbidden", e.Code);
        Assert.Equal(HttpStatusCode.Forbidden, e.StatusCode);
        Assert.Single(handler.Calls);
    }

    [Theory]
    [InlineData("https://app.fullobby.com/auth/passkey#confirm.t", "https://api.fullobby.com", true)]
    [InlineData("https://api.fullobby.com/auth/passkey#confirm.t", "https://api.fullobby.com", true)]
    [InlineData("https://app-dev.fullobby.com/auth/passkey", "https://api-dev.fullobby.com", true)]
    [InlineData("http://localhost:3000/auth/passkey", "http://localhost:3000", true)]
    [InlineData("http://app.fullobby.com/auth/passkey", "https://api.fullobby.com", false)]
    [InlineData("http://app.fullobby.com/auth/passkey", "http://api.fullobby.com", false)]
    [InlineData("https://fullobby.com.evil.example/auth/passkey", "https://api.fullobby.com", false)]
    [InlineData("https://evilfullobby.com/auth/passkey", "https://api.fullobby.com", false)]
    [InlineData("https://app.fullobby.com@evil.example/auth/passkey", "https://api.fullobby.com", false)]
    [InlineData("https://user@app.fullobby.com/auth/passkey", "https://api.fullobby.com", false)]
    [InlineData("https://203.0.113.9/auth/passkey", "https://203.0.113.10", false)]
    [InlineData("file:///C:/Windows/System32/calc.exe", "https://api.fullobby.com", false)]
    [InlineData("fullobby://auth/passkey", "https://api.fullobby.com", false)]
    [InlineData("not a url", "https://api.fullobby.com", false)]
    public void OnlyTheApisOwnSiteIsOpened(string url, string apiBaseUrl, bool trusted) =>
        Assert.Equal(trusted, PasskeyConfirmation.IsTrustedUrl(url, apiBaseUrl));
}
