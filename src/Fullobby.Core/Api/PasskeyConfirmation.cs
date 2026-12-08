namespace Fullobby.Core.Api;

/// <summary>
/// Runs an API call that an account with a passkey has to confirm.
///
/// On such an account the API refuses a handful of calls (rotate the API key, link or unlink a
/// provider, delete the account) with <c>403 passkey_required</c> until the passkey is presented.
/// The app has a sign-in but no passkey prompt, so it asks the API for a single-use link, opens
/// it in the browser, waits until the person has confirmed there, and sends the call again. The
/// link confirms that one call and nothing else.
/// </summary>
public sealed class PasskeyConfirmation(SeedingApiClient api)
{
    /// <summary><see cref="ApiException.Code"/> the API gives a call held for the passkey.</summary>
    public const string Required = "passkey_required";

    /// <summary><see cref="ApiException.Code"/> of the failure thrown here when the person did not
    /// confirm (the link expired, or the browser could not be opened). Its message can be shown.</summary>
    public const string NotConfirmed = "passkey_not_confirmed";

    /// <summary>How often to ask the API whether the link was used.</summary>
    public TimeSpan PollInterval { get; init; } = TimeSpan.FromSeconds(2);

    /// <summary>The longest to wait, whatever lifetime the API reports for the link.</summary>
    public TimeSpan MaxWait { get; init; } = TimeSpan.FromMinutes(5);

    /// <summary>Run <paramref name="call"/>; if it is held for the passkey, get it confirmed in the
    /// browser and run it again. <paramref name="method"/> and <paramref name="path"/> name the
    /// call exactly as <paramref name="call"/> sends it. <paramref name="openBrowser"/> opens the
    /// confirmation page and says whether it could.</summary>
    public async Task<T> RunAsync<T>(
        HttpMethod method, string path, Func<Task<T>> call, Func<string, bool> openBrowser,
        CancellationToken ct = default)
    {
        try
        {
            return await call().ConfigureAwait(false);
        }
        catch (ApiException e) when (e.Code == Required)
        {
            // Held for the passkey: confirm below, then send it again.
        }

        await ConfirmAsync(method, path, openBrowser, ct).ConfigureAwait(false);
        return await call().ConfigureAwait(false);
    }

    /// <summary><see cref="RunAsync{T}"/> for a call with no result.</summary>
    public async Task RunVoidAsync(
        HttpMethod method, string path, Func<Task> call, Func<string, bool> openBrowser,
        CancellationToken ct = default)
    {
        Func<Task<bool>> wrapped = async () =>
        {
            await call().ConfigureAwait(false);
            return true;
        };
        await RunAsync(method, path, wrapped, openBrowser, ct).ConfigureAwait(false);
    }

    private async Task ConfirmAsync(
        HttpMethod method, string path, Func<string, bool> openBrowser, CancellationToken ct)
    {
        var handoff = await api.StartPasskeyHandoffAsync(method, path, ct).ConfigureAwait(false);
        if (string.IsNullOrEmpty(handoff.Ticket) || !IsTrustedUrl(handoff.Url, ApiConfig.BaseUrl))
        {
            throw new ApiException("The server sent a confirmation link this app won't open.", NotConfirmed);
        }
        if (!openBrowser(handoff.Url))
        {
            throw new ApiException("Couldn't open your browser to confirm with your passkey.", NotConfirmed);
        }

        var wait = TimeSpan.FromSeconds(Math.Max(1, handoff.ExpiresIn));
        if (wait > MaxWait)
        {
            wait = MaxWait;
        }
        var deadline = DateTimeOffset.UtcNow + wait;
        while (true)
        {
            await Task.Delay(PollInterval, ct).ConfigureAwait(false);
            var state = await api.GetPasskeyHandoffStateAsync(handoff.Ticket, ct).ConfigureAwait(false);
            if (state.State == "confirmed")
            {
                return;
            }
            if (state.State == "expired" || DateTimeOffset.UtcNow >= deadline)
            {
                throw new ApiException(
                    "That wasn't confirmed with your passkey in time, so nothing was changed. Try again.",
                    NotConfirmed);
            }
        }
    }

    /// <summary>Whether a confirmation link from the API is one to open: the same scheme as the
    /// API (https, except against a local development API), on the API's own host or a sibling of
    /// it (<c>api.example.com</c> and <c>app.example.com</c>). Anything else is refused, so a
    /// compromised or spoofed API can't send the person to a look-alike page.</summary>
    public static bool IsTrustedUrl(string url, string apiBaseUrl)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var target)
            || !Uri.TryCreate(apiBaseUrl, UriKind.Absolute, out var apiUri))
        {
            return false;
        }
        if (!string.Equals(target.Scheme, apiUri.Scheme, StringComparison.Ordinal))
        {
            return false;
        }
        var https = string.Equals(target.Scheme, Uri.UriSchemeHttps, StringComparison.Ordinal);
        var localHttp = string.Equals(target.Scheme, Uri.UriSchemeHttp, StringComparison.Ordinal) && apiUri.IsLoopback;
        if (!https && !localHttp)
        {
            return false;
        }
        if (!string.IsNullOrEmpty(target.UserInfo))
        {
            return false;
        }
        if (string.Equals(target.Host, apiUri.Host, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }
        var site = Site(apiUri);
        return site is not null && string.Equals(site, Site(target), StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>The last two labels of a DNS host (<c>example.com</c>); null for an address or a
    /// single-label host, which have no siblings.</summary>
    private static string? Site(Uri uri)
    {
        if (uri.HostNameType != UriHostNameType.Dns)
        {
            return null;
        }
        var labels = uri.Host.Split('.');
        return labels.Length < 2 ? null : labels[^2] + "." + labels[^1];
    }
}
