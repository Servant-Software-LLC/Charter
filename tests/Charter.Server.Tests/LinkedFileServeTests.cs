using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading.Tasks;
using Charter.Server;
using Xunit;

namespace Charter.Server.Tests;

/// <summary>
/// Charter #273: a relative link in a plan opened a blank page, because a followed link carries no
/// <c>?key=</c> (401) and, even with the key, the server returned the plan whatever path was asked for. These
/// facts pin the fix: a keyed page load sets a per-session cookie, a link GET presenting it is served the
/// FILE it names (markdown rendered read-only, without the SDK), and confinement and the API gates are unchanged.
/// </summary>
[Trait("Category", "ReviewServer")]
public sealed class LinkedFileServeTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "charter-links-" + Guid.NewGuid().ToString("N"));

    public LinkedFileServeTests()
    {
        Directory.CreateDirectory(Path.Combine(_dir, "notes"));
        File.WriteAllText(Path.Combine(_dir, "plan.charter.md"), "# The Plan\n\n[sibling](other.md)\n");
        File.WriteAllText(Path.Combine(_dir, "other.md"), "# Sibling Document Heading\n\nBody.\n");
        File.WriteAllText(Path.Combine(_dir, "notes", "data.json"), "{\"a\":1}");
        File.WriteAllText(Path.Combine(_dir, ".env"), "TOKEN=SECRET-VALUE");
    }

    public void Dispose()
    {
        try
        {
            Directory.Delete(_dir, recursive: true);
        }
        catch (IOException)
        {
        }
    }

    [Fact]
    public async Task KeyedPageLoad_SetsCookie_ThatLetsALinkedMarkdownFileBeServedReadOnly()
    {
        var session = ReviewSession.Create(Path.Combine(_dir, "plan.charter.md"));
        using var server = ReviewServer.Start(
            session, new ReviewServerOptions { BindAddress = IPAddress.Loopback, Port = 0 });
        using var handler = new HttpClientHandler { CookieContainer = new CookieContainer() };
        using var client = new HttpClient(handler);

        using (var page = await client.GetAsync(new Uri(server.Address, "?key=" + session.Key.Value)))
        {
            Assert.Equal(HttpStatusCode.OK, page.StatusCode);
            var cookie = Assert.Single(page.Headers.GetValues("Set-Cookie"));
            Assert.Contains("HttpOnly", cookie);
            Assert.Contains("SameSite=Strict", cookie);
        }

        // What a click sends: the bare path, no query string.
        using var linked = await client.GetAsync(new Uri(server.Address, "other.md"));
        Assert.Equal(HttpStatusCode.OK, linked.StatusCode);
        var body = await linked.Content.ReadAsStringAsync();
        Assert.Contains("Sibling Document Heading", body);
        Assert.DoesNotContain("The Plan", body);
        Assert.DoesNotContain("data-charter-sdk", body);
        Assert.Contains("default-src 'none'", linked.Headers.GetValues("Content-Security-Policy").Single());
        Assert.DoesNotContain("script-src", linked.Headers.GetValues("Content-Security-Policy").Single());

        using var nested = await client.GetAsync(new Uri(server.Address, "notes/data.json"));
        Assert.Equal(HttpStatusCode.OK, nested.StatusCode);
        Assert.Equal("{\"a\":1}", await nested.Content.ReadAsStringAsync());

        using var missing = await client.GetAsync(new Uri(server.Address, "decisions/0002-foo.md"));
        Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);
        Assert.Contains("plan's directory", await missing.Content.ReadAsStringAsync());

        using var dotfile = await client.GetAsync(new Uri(server.Address, ".env"));
        Assert.Equal(HttpStatusCode.NotFound, dotfile.StatusCode);
        Assert.DoesNotContain("SECRET-VALUE", await dotfile.Content.ReadAsStringAsync());

        // The plan itself, by its own name, is still the annotatable page.
        using var self = await client.GetAsync(new Uri(server.Address, "plan.charter.md"));
        Assert.Contains("data-charter-sdk", await self.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task LinkedFile_WithNeitherKeyNorCookie_IsRefused()
    {
        var session = ReviewSession.Create(Path.Combine(_dir, "plan.charter.md"));
        using var server = ReviewServer.Start(
            session, new ReviewServerOptions { BindAddress = IPAddress.Loopback, Port = 0 });
        using var client = new HttpClient();

        using var response = await client.GetAsync(new Uri(server.Address, "other.md"));
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);

        using var forged = new HttpRequestMessage(HttpMethod.Get, new Uri(server.Address, "other.md"));
        forged.Headers.Add("Cookie", $"charter-key-{server.Address.Port}=not-the-key");
        using var forgedResponse = await client.SendAsync(forged);
        Assert.Equal(HttpStatusCode.Unauthorized, forgedResponse.StatusCode);
    }

    [Fact]
    public async Task Cookie_DoesNotAuthorizeTheApi()
    {
        var session = ReviewSession.Create(Path.Combine(_dir, "plan.charter.md"));
        using var server = ReviewServer.Start(
            session, new ReviewServerOptions { BindAddress = IPAddress.Loopback, Port = 0 });
        using var client = new HttpClient();

        using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(server.Address, "api/annotations"));
        request.Headers.Add("Cookie", $"charter-key-{server.Address.Port}={session.Key.Value}");
        using var response = await client.SendAsync(request);
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }
}
