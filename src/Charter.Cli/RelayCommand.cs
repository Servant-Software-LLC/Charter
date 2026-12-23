using System.CommandLine;
using Charter.Server;

namespace Charter.Cli;

/// <summary>
/// <c>charter relay login|status|logout</c>: attach this machine to a review relay the user operates
/// (Charter #279), so <c>charter review --relay</c> can make a review reachable from another device.
/// </summary>
/// <remarks>
/// Charter ships with no relay address, and nothing here runs unless the user asks for it. Attaching uses a
/// short code approved in a signed-in browser, so no token is typed on a command line or pasted into a chat.
/// </remarks>
internal static class RelayCommand
{
    private static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(20);

    /// <summary>Root command hosting the <c>relay</c> group.</summary>
    public static RootCommand BuildRoot()
    {
        var urlArgument = new Argument<string>("url")
        {
            Description = "The relay's address, for example https://charter.example.com.",
        };
        var login = new Command("login", "Attach this machine to a review relay by approving a code in the browser.")
        {
            urlArgument,
        };
        login.SetAction((parseResult, ct) => Guard(() => LoginAsync(parseResult.GetValue(urlArgument)!, ct)));

        var status = new Command("status", "Show the relay this machine is attached to and whether its token still works.");
        status.SetAction((_, ct) => Guard(() => StatusAsync(ct)));

        var logout = new Command("logout", "Detach this machine from its relay and forget the token.");
        logout.SetAction((_, ct) => Guard(() => LogoutAsync(ct)));

        var relay = new Command("relay", "Attach this machine to a review relay, so a review can be opened from another device.")
        {
            login,
            status,
            logout,
        };
        relay.SetAction(_ =>
        {
            Console.WriteLine("Usage: charter relay login <url> | status | logout");
            Console.WriteLine("Then: charter review <plan.charter.md> --relay");
            return 0;
        });

        return new RootCommand("Charter — visual, reviewable plans your agent drafts, annotated in place.")
        {
            relay,
        };
    }

    private static async Task<int> Guard(Func<Task<int>> body)
    {
        try
        {
            return await body();
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or UnauthorizedAccessException or TaskCanceledException)
        {
            Console.Error.WriteLine($"charter relay: {ex.Message}");
            return 1;
        }
    }

    private static async Task<int> LoginAsync(string urlText, CancellationToken ct)
    {
        var url = RelayAccountClient.ParseRelayUrl(urlText);
        if (url is null)
        {
            Console.Error.WriteLine(
                $"charter relay: '{urlText}' is not a relay address. Give an https:// URL (http:// is accepted for localhost only).");
            return 1;
        }

        using var http = new HttpClient { Timeout = RequestTimeout };
        var client = new RelayAccountClient(http, url);
        var prompt = await client.StartLoginAsync(Environment.MachineName, ct);

        Console.WriteLine("To attach this machine, open this link in a browser where you are signed in to the relay:");
        Console.WriteLine();
        Console.WriteLine($"  {prompt.VerifyUrl}");
        Console.WriteLine();
        Console.WriteLine($"and approve the code {prompt.UserCode}. Waiting (the code expires in {prompt.ExpiresIn / 60} minutes)...");
        Console.Out.Flush();

        var interval = TimeSpan.FromSeconds(Math.Clamp(prompt.Interval, 1, 30));
        while (true)
        {
            await Task.Delay(interval, ct);
            RelayAccount? account;
            try
            {
                account = await client.PollLoginAsync(prompt.DeviceCode, ct);
            }
            catch (TimeoutException ex)
            {
                Console.Error.WriteLine($"charter relay: {ex.Message}. Run `charter relay login` again.");
                return 1;
            }

            if (account is null)
            {
                continue;
            }

            RelayConfig.WriteAccount(RelayConfig.DefaultDirectory(), account);
            Console.WriteLine($"Attached to {url} as {account.Login}.");
            Console.WriteLine("Start a review that is reachable from another device with: charter review <plan.charter.md> --relay");
            return 0;
        }
    }

    private static async Task<int> StatusAsync(CancellationToken ct)
    {
        var account = RelayConfig.ReadAccount(RelayConfig.DefaultDirectory());
        if (account is null)
        {
            Console.WriteLine("No relay is attached. Charter reviews are loopback-only until you run: charter relay login <url>");
            return 0;
        }

        using var http = new HttpClient { Timeout = RequestTimeout };
        var status = await new RelayAccountClient(http, new Uri(account.Url)).StatusAsync(account.Token, ct);
        if (status is null)
        {
            Console.WriteLine($"Attached to {account.Url}, but the relay no longer accepts this machine's token.");
            Console.WriteLine("Run `charter relay login` again.");
            return 1;
        }

        Console.WriteLine($"Attached to {account.Url} as {status.Login} (machine: {status.Machine}). The token works.");
        return 0;
    }

    private static async Task<int> LogoutAsync(CancellationToken ct)
    {
        var directory = RelayConfig.DefaultDirectory();
        var account = RelayConfig.ReadAccount(directory);
        if (account is null)
        {
            Console.WriteLine("No relay is attached.");
            return 0;
        }

        // Forget the token locally first: a relay that cannot be reached must not keep this machine attached.
        RelayConfig.DeleteAccount(directory);
        try
        {
            using var http = new HttpClient { Timeout = RequestTimeout };
            await new RelayAccountClient(http, new Uri(account.Url)).RevokeAsync(account.Token, ct);
            Console.WriteLine($"Detached from {account.Url}.");
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            Console.WriteLine($"Forgot the token for {account.Url}, but could not reach the relay to revoke it there ({ex.Message}).");
        }

        return 0;
    }
}
