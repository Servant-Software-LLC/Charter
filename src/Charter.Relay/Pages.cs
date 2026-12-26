using System.Net;
using System.Text;

namespace Charter.Relay;

/// <summary>The relay's own few pages. Plain HTML, no script, readable on a phone.</summary>
internal static class Pages
{
    private const string Style =
        ":root{color-scheme:light dark}"
        + "body{font:16px/1.5 system-ui,sans-serif;max-width:34rem;margin:0 auto;padding:2rem 1rem}"
        + "h1{font-size:1.35rem}a{color:inherit}"
        + "ul{list-style:none;padding:0}li{padding:.75rem 0;border-top:1px solid #8884}"
        + ".dim{opacity:.7;font-size:.9rem}.code{font:600 1.5rem ui-monospace,monospace;letter-spacing:.1em}"
        + "button,.button{font:inherit;padding:.6rem 1.1rem;border-radius:.5rem;border:1px solid #8888;"
        + "background:#2563eb;color:#fff;text-decoration:none;display:inline-block}"
        + "input{font:inherit;padding:.5rem;border-radius:.4rem;border:1px solid #8888;width:11rem}";

    public static string SignedOut() => Page("Charter review relay",
        "<p>Sign in to open a plan that is under review.</p>"
        + "<p><a class=\"button\" href=\"/signin\">Sign in with GitHub</a></p>");

    public static string Denied() => Page("Not allowed",
        "<p>That GitHub account is not on this relay's allow-list.</p>"
        + "<p><a href=\"/signout\">Sign out</a></p>");

    public static string NotFound() => Page("Not found",
        "<p>There is no review at this address.</p><p><a href=\"/\">Your reviews</a></p>");

    public static string Offline(string plan) => Page("The authoring session is offline",
        $"<p><strong>{E(plan)}</strong> is not being served right now. The machine that runs "
        + "<code>charter review</code> for it is asleep, disconnected, or has stopped the review.</p>"
        + "<p>Reopen this link when it is back. Nothing you sent earlier is lost: it went straight to that "
        + "machine.</p><p><a href=\"\">Try again</a> · <a href=\"/\">Your reviews</a></p>");

    public static string Home(string login, IReadOnlyList<(ReviewRecord Review, bool Online)> reviews,
        IReadOnlyList<MachineRecord> machines)
    {
        var body = new StringBuilder();
        if (reviews.Count == 0)
        {
            body.Append("<p>No reviews yet. Start one with <code>charter review &lt;plan&gt; --relay</code>.</p>");
        }
        else
        {
            body.Append("<ul>");
            foreach (var (review, online) in reviews)
            {
                body.Append("<li>");
                body.Append(online
                    ? $"<a href=\"/r/{E(review.Id)}/\"><strong>{E(review.Plan)}</strong></a> <span class=\"dim\">· online</span>"
                    : $"{E(review.Plan)} <span class=\"dim\">· offline, last seen {review.LastSeenUtc:yyyy-MM-dd HH:mm} UTC</span>");
                body.Append("</li>");
            }

            body.Append("</ul>");
        }

        body.Append($"<p class=\"dim\">Signed in as {E(login)} · {machines.Count} machine(s) attached · "
            + "<a href=\"/device\">Attach a machine</a> · <a href=\"/signout\">Sign out</a></p>");
        return Page("Your reviews", body.ToString());
    }

    public static string DeviceForm(string? message) => Page("Attach a machine",
        (message is null ? "" : $"<p><strong>{E(message)}</strong></p>")
        + "<p>Enter the code <code>charter relay login</code> printed.</p>"
        + "<form method=\"get\" action=\"/device\"><input name=\"code\" autocapitalize=\"characters\" "
        + "autocomplete=\"off\" placeholder=\"XXXX-XXXX\"> <button>Continue</button></form>");

    public static string DeviceConfirm(string userCode, string machine, string login) => Page("Attach this machine?",
        $"<p>A machine calling itself <strong>{E(machine)}</strong> is asking to register reviews as "
        + $"<strong>{E(login)}</strong>.</p><p class=\"code\">{E(userCode)}</p>"
        + "<p>Approve only if this code is on your own terminal right now.</p>"
        + $"<form method=\"post\" action=\"/device\"><input type=\"hidden\" name=\"code\" value=\"{E(userCode)}\">"
        + "<button>Approve</button></form>");

    public static string DeviceDone() => Page("Machine attached",
        "<p>The machine is attached. Return to the terminal: <code>charter relay login</code> finishes by "
        + "itself.</p><p><a href=\"/\">Your reviews</a></p>");

    private static string Page(string title, string body) =>
        "<!doctype html><html lang=\"en\"><head><meta charset=\"utf-8\">"
        + "<meta name=\"viewport\" content=\"width=device-width,initial-scale=1\">"
        + "<meta name=\"robots\" content=\"noindex\">"
        + $"<title>{E(title)}</title><style>{Style}</style></head><body><h1>{E(title)}</h1>{body}</body></html>";

    private static string E(string text) => WebUtility.HtmlEncode(text);
}
