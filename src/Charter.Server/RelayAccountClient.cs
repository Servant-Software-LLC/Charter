using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;

namespace Charter.Server;

/// <summary>What the relay tells <c>charter relay login</c> to show the person at the terminal.</summary>
public sealed record RelayLoginPrompt(string DeviceCode, string UserCode, string VerifyUrl, int ExpiresIn, int Interval);

/// <summary>The relay's answer about this machine's token.</summary>
public sealed record RelayMachineStatus(string Login, string Machine);

/// <summary>
/// The CLI's calls to a relay's machine API (Charter #279): attach this machine by an approved code, check
/// the token, and revoke it.
/// </summary>
public sealed class RelayAccountClient(HttpClient http, Uri relayUrl)
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    /// <summary>
    /// A relay URL a person typed, as a base URI ending in <c>/</c>, or null when it is not an absolute
    /// http(s) URL. Plain http is accepted for loopback only: a token must not cross a network in the clear.
    /// </summary>
    public static Uri? ParseRelayUrl(string? text)
    {
        if (!Uri.TryCreate(text, UriKind.Absolute, out var url) || !string.IsNullOrEmpty(url.Query))
        {
            return null;
        }

        var secure = url.Scheme == Uri.UriSchemeHttps;
        var loopbackHttp = url.Scheme == Uri.UriSchemeHttp && url.IsLoopback;
        if (!secure && !loopbackHttp)
        {
            return null;
        }

        return new Uri(url.GetLeftPart(UriPartial.Authority) + "/");
    }

    /// <summary>Ask the relay for a code the owner approves in a signed-in browser.</summary>
    public async Task<RelayLoginPrompt> StartLoginAsync(string machineName, CancellationToken ct)
    {
        using var response = await http.PostAsJsonAsync(new Uri(relayUrl, "api/device/start"), new { machine = machineName }, Json, ct);
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<RelayLoginPrompt>(Json, ct)
            ?? throw new HttpRequestException("the relay sent an empty answer");
    }

    /// <summary>
    /// One poll for the approved token. Returns the account once approved, null while still waiting, and
    /// throws <see cref="TimeoutException"/> when the code has expired.
    /// </summary>
    public async Task<RelayAccount?> PollLoginAsync(string deviceCode, CancellationToken ct)
    {
        using var response = await http.PostAsJsonAsync(new Uri(relayUrl, "api/device/poll"), new { deviceCode }, Json, ct);
        if (response.StatusCode == HttpStatusCode.Accepted)
        {
            return null;
        }

        if (response.StatusCode == HttpStatusCode.Gone)
        {
            throw new TimeoutException("the code expired before it was approved");
        }

        response.EnsureSuccessStatusCode();
        var approved = await response.Content.ReadFromJsonAsync<Approved>(Json, ct)
            ?? throw new HttpRequestException("the relay sent an empty answer");
        return new RelayAccount(relayUrl.ToString(), approved.Token, approved.Login);
    }

    /// <summary>Who the relay says <paramref name="token"/> belongs to, or null when it no longer accepts it.</summary>
    public async Task<RelayMachineStatus?> StatusAsync(string token, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(relayUrl, "api/machine"));
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        using var response = await http.SendAsync(request, ct);
        if (response.StatusCode == HttpStatusCode.Unauthorized)
        {
            return null;
        }

        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<RelayMachineStatus>(Json, ct);
    }

    /// <summary>Ask the relay to forget <paramref name="token"/>. False when it did not know it.</summary>
    public async Task<bool> RevokeAsync(string token, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Delete, new Uri(relayUrl, "api/machine"));
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        using var response = await http.SendAsync(request, ct);
        return response.IsSuccessStatusCode;
    }

    private sealed record Approved(string Token, string Login);
}
