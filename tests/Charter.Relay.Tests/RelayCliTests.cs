using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Text.RegularExpressions;
using Charter.Server;
using Xunit;
using Xunit.Sdk;

namespace Charter.Relay.Tests;

/// <summary>
/// The real <c>charter</c> binary against the real relay (Charter #279): <c>relay login</c>,
/// <c>review --relay</c>, and above all what a review does when no relay was asked for.
/// </summary>
public sealed partial class RelayCliTests
{
    private const string LoopbackReadyPrefix = "Charter review server ready: ";
    private const string RelayReadyPrefix = "Charter review relay ready: ";

    [Fact]
    public async Task A_plain_review_makes_no_outbound_connection_even_with_a_relay_attached()
    {
        // The strongest form of "the relay is optional": this machine IS attached to a relay, and a review
        // started without --relay still never touches it.
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var stateDir = NewDirectory();
        RelayConfig.WriteAccount(Path.Combine(stateDir, "relay"),
            new RelayAccount($"http://127.0.0.1:{((IPEndPoint)listener.LocalEndpoint).Port}/", "token", "alice"));

        using var review = StartCharter(stateDir, "review", NewPlan(), "--no-open");
        try
        {
            var ready = await ReadLineStartingAsync(review, LoopbackReadyPrefix);
            using var loopback = new HttpClient();
            using var page = await loopback.GetAsync(ready[LoopbackReadyPrefix.Length..]);
            Assert.Equal(HttpStatusCode.OK, page.StatusCode);

            await Task.Delay(500);
            Assert.False(listener.Pending(), "a review started without --relay connected to the relay");
        }
        finally
        {
            Kill(review);
        }
    }

    [Fact]
    public async Task Relay_without_an_attached_relay_is_an_error_that_says_how_to_fix_it()
    {
        using var review = StartCharter(NewDirectory(), "review", NewPlan(), "--no-open", "--relay");
        var stdout = review.StandardOutput.ReadToEndAsync();
        var stderr = await review.StandardError.ReadToEndAsync();
        await review.WaitForExitAsync();

        Assert.Equal(1, review.ExitCode);
        Assert.Contains("charter relay login", stderr);
        Assert.DoesNotContain(LoopbackReadyPrefix, await stdout);
    }

    [Fact]
    public async Task A_relay_that_cannot_be_reached_does_not_stop_the_loopback_review()
    {
        using var closed = new TcpListener(IPAddress.Loopback, 0);
        closed.Start();
        var deadPort = ((IPEndPoint)closed.LocalEndpoint).Port;
        closed.Stop();
        var stateDir = NewDirectory();
        RelayConfig.WriteAccount(Path.Combine(stateDir, "relay"), new RelayAccount($"http://127.0.0.1:{deadPort}/", "token", "alice"));

        using var review = StartCharter(stateDir, "review", NewPlan(), "--no-open", "--relay");
        var stderr = new List<string>();
        review.ErrorDataReceived += (_, line) =>
        {
            if (line.Data is not null)
            {
                lock (stderr)
                {
                    stderr.Add(line.Data);
                }
            }
        };
        review.BeginErrorReadLine();
        try
        {
            var ready = await ReadLineStartingAsync(review, LoopbackReadyPrefix, drainStderr: false);
            using var loopback = new HttpClient();

            await WaitUntilAsync(() =>
            {
                lock (stderr)
                {
                    return stderr.Any(line => line.Contains("could not relay", StringComparison.Ordinal));
                }
            });

            using var page = await loopback.GetAsync(ready[LoopbackReadyPrefix.Length..]);
            Assert.Equal(HttpStatusCode.OK, page.StatusCode);
            Assert.False(review.HasExited);
        }
        finally
        {
            Kill(review);
        }
    }

    [Fact]
    public async Task Login_then_a_relayed_review_is_reachable_at_the_printed_public_url()
    {
        await using var relay = await RelayTestHost.StartAsync("alice");
        var stateDir = NewDirectory();

        // charter relay login: the CLI prints a link and a code; the owner approves in a signed-in browser.
        using (var login = StartCharter(stateDir, "relay", "login", relay.Origin.ToString()))
        {
            string? code = null;
            while (code is null)
            {
                var line = await login.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(45))
                    ?? throw new XunitException("charter relay login printed no code");
                var match = UserCode().Match(line);
                code = match.Success ? match.Value : null;
            }

            using var alice = relay.Client("alice");
            using var approve = new HttpRequestMessage(HttpMethod.Post, "/device")
            {
                Content = new FormUrlEncodedContent(new Dictionary<string, string> { ["code"] = code }),
            };
            approve.Headers.Add("Origin", relay.OriginHeader);
            (await alice.SendAsync(approve)).EnsureSuccessStatusCode();

            await login.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(45));
            Assert.Equal(0, login.ExitCode);
        }

        var accountPath = Path.Combine(stateDir, "relay", "account.json");
        Assert.True(File.Exists(accountPath));
        if (!OperatingSystem.IsWindows())
        {
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(accountPath));
        }

        var status = await RunCharterAsync(stateDir, "relay", "status");
        Assert.Equal(0, status.ExitCode);
        Assert.Contains("alice", status.StdOut);

        // charter review --relay: the loopback line first (agents parse it), then the public URL.
        var plan = NewPlan();
        string firstUrl;
        using (var review = StartCharter(stateDir, "review", plan, "--no-open", "--relay"))
        {
            try
            {
                var loopbackLine = await ReadLineStartingAsync(review, LoopbackReadyPrefix);
                firstUrl = (await ReadLineStartingAsync(review, RelayReadyPrefix))[RelayReadyPrefix.Length..];
                var key = loopbackLine[(loopbackLine.IndexOf("?key=", StringComparison.Ordinal) + 5)..];
                Assert.DoesNotContain(key, firstUrl);

                using var alice = relay.Client("alice");
                var html = await alice.GetStringAsync(firstUrl);
                Assert.Contains("Relayed From The CLI", html);
                Assert.DoesNotContain(key, html);

                // `charter sessions` says where the review is reachable, and still never prints the key.
                var sessions = await RunCharterAsync(stateDir, "sessions");
                Assert.Contains(firstUrl, sessions.StdOut);
                Assert.DoesNotContain(key, sessions.StdOut);
            }
            finally
            {
                Kill(review);
            }
        }

        // The link is stable: restarting the review for the same plan prints the same public URL.
        using (var again = StartCharter(stateDir, "review", plan, "--no-open", "--relay"))
        {
            try
            {
                Assert.Equal(firstUrl, (await ReadLineStartingAsync(again, RelayReadyPrefix))[RelayReadyPrefix.Length..]);
            }
            finally
            {
                Kill(again);
            }
        }

        var logout = await RunCharterAsync(stateDir, "relay", "logout");
        Assert.Equal(0, logout.ExitCode);
        Assert.False(File.Exists(accountPath));
        var after = await RunCharterAsync(stateDir, "relay", "status");
        Assert.Contains("No relay is attached", after.StdOut);
    }

    [GeneratedRegex("[A-Z2-9]{4}-[A-Z2-9]{4}")]
    private static partial Regex UserCode();

    private static string NewDirectory()
    {
        var directory = Path.Combine(Path.GetTempPath(), "charter-relay-cli-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        return directory;
    }

    private static string NewPlan()
    {
        var path = Path.Combine(NewDirectory(), "plan.charter.md");
        File.WriteAllText(path, "---\ncharter-format-version: 1\n---\n\n# Relayed From The CLI\n\nBody.\n");
        return path;
    }

    private static Process StartCharter(string stateDir, params string[] args)
    {
        var startInfo = new ProcessStartInfo("dotnet")
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        startInfo.ArgumentList.Add("exec");
        startInfo.ArgumentList.Add(CharterCliDllPath());
        foreach (var arg in args)
        {
            startInfo.ArgumentList.Add(arg);
        }

        startInfo.Environment["CHARTER_STATE_DIR"] = stateDir;
        return Process.Start(startInfo) ?? throw new XunitException("could not start charter");
    }

    private static async Task<(int ExitCode, string StdOut, string StdErr)> RunCharterAsync(string stateDir, params string[] args)
    {
        using var process = StartCharter(stateDir, args);
        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(60));
        return (process.ExitCode, await stdout, await stderr);
    }

    private static async Task<string> ReadLineStartingAsync(Process process, string prefix, bool drainStderr = true)
    {
        if (drainStderr)
        {
            // Fire-and-forget, so a warning can never fill the pipe and stall the child. Harmless to repeat.
            _ = DrainOnceAsync(process);
        }

        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        while (true)
        {
            var line = await process.StandardOutput.ReadLineAsync(timeout.Token)
                ?? throw new XunitException($"charter exited before printing '{prefix}'");
            if (line.StartsWith(prefix, StringComparison.Ordinal))
            {
                return line;
            }
        }
    }

    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<Process, Task> Drains = new();

    private static Task DrainOnceAsync(Process process) =>
        Drains.GetValue(process, started => started.StandardError.ReadToEndAsync());

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow.AddSeconds(45);
        while (!condition())
        {
            Assert.True(DateTime.UtcNow < deadline, "the condition was not met in time");
            await Task.Delay(50);
        }
    }

    private static void Kill(Process process)
    {
        try
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
                process.WaitForExit(5000);
            }
        }
        catch (InvalidOperationException)
        {
        }
    }

    private static string CharterCliDllPath()
    {
        var path = typeof(RelayCliTests).Assembly.GetCustomAttributes<AssemblyMetadataAttribute>()
            .FirstOrDefault(attribute => attribute.Key == "CharterCliPath")?.Value;
        Assert.False(string.IsNullOrEmpty(path), "The build did not set the CharterCliPath assembly metadata.");
        Assert.True(File.Exists(path), $"Built Charter.Cli.dll not found at '{path}'.");
        return path!;
    }
}
