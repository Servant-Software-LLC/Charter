using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading.Tasks;
using Charter.Server;
using Xunit;

namespace Charter.Server.Tests;

/// <summary>
/// Charter #233: a parked /api/poll holds its socket for the whole long-poll even after the client has gone,
/// and clients that dropped long-polls quickly piled them up until the server aborted (exit 134 at ~10k open
/// sockets). At most <see cref="ReviewServer.MaxParkedPolls"/> may wait; the next is answered at once.
/// </summary>
[Trait("Category", "ReviewServer")]
public sealed class ParkedPollCapTests
{
    [Fact]
    public async Task A_long_poll_over_the_cap_is_answered_at_once_and_not_parked()
    {
        var planPath = Path.Combine(Path.GetTempPath(), "charter-parked-" + Guid.NewGuid().ToString("N") + ".charter.md");
        await File.WriteAllTextAsync(planPath, "# Parked\n\nA paragraph.\n");
        try
        {
            var session = ReviewSession.Create(planPath);
            using var server = ReviewServer.Start(
                session, new ReviewServerOptions { BindAddress = IPAddress.Loopback, Port = 0 });
            using var client = new HttpClient { Timeout = TimeSpan.FromSeconds(60) };
            var poll = new Uri(server.Address, "api/poll?key=" + session.Key.Value);

            var parked = Enumerable.Range(0, ReviewServer.MaxParkedPolls).Select(_ => client.GetAsync(poll)).ToArray();
            await Task.Delay(500);
            Assert.All(parked, task => Assert.False(task.IsCompleted, "a long-poll under the cap should be waiting"));

            using var overCap = await client.GetAsync(poll);
            Assert.Equal(HttpStatusCode.OK, overCap.StatusCode);
            Assert.Equal("[]", (await overCap.Content.ReadAsStringAsync()).Trim());

            // Not a time limit: a loaded CI runner took 5.7s to answer. A parked poll waits the whole window, and
            // these started first, so they would have finished before the over-cap one had it been parked too.
            Assert.All(parked, task => Assert.False(task.IsCompleted, "the over-cap poll was parked, not answered at once"));
        }
        finally
        {
            File.Delete(planPath);
        }
    }
}
