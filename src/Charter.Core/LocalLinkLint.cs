using Markdig.Syntax;
using Markdig.Syntax.Inlines;

namespace Charter.Core;

/// <summary>
/// The local-link lint (Charter #273): links and images in a plan that point at a LOCAL file the review
/// server cannot serve.
/// </summary>
/// <remarks>
/// <para>
/// <c>charter review</c> serves the plan's directory and everything below it, and nothing else — that root is
/// the server's path confinement, and it is not widened for a link. So a relative link that climbs above the
/// plan's directory (<c>../decisions/0002-foo.md</c>), a root-absolute path (<c>/docs/x.md</c>), a
/// <c>file:</c> URL, or a link to a file that does not exist will not open from the review page. Before this
/// lint the click simply landed on a blank tab, and the author had no hint until a reviewer reported it.
/// </para>
/// <para>
/// Warned, never refused: the link is still correct markdown, it still works on GitHub and in an editor, and
/// the handoff carries it unchanged. The warning is about the REVIEW PAGE only.
/// </para>
/// </remarks>
public static class LocalLinkLint
{
    /// <summary>
    /// Every link or image in <paramref name="markdown"/> whose target is a local path the review server for a
    /// plan in <paramref name="planDirectory"/> cannot serve, in document order. Web links (<c>https:</c>,
    /// <c>mailto:</c>, ...) and in-page <c>#fragment</c> links are never reported.
    /// </summary>
    public static IReadOnlyList<UnservableLink> Find(string markdown, string planDirectory)
    {
        if (string.IsNullOrEmpty(markdown) || string.IsNullOrEmpty(planDirectory))
        {
            return Array.Empty<UnservableLink>();
        }

        var root = Path.GetFullPath(planDirectory);
        var found = new List<UnservableLink>();
        foreach (var link in CharterMarkdown.ParseDocument(markdown).Descendants<LinkInline>())
        {
            var url = link.Url;
            if (string.IsNullOrWhiteSpace(url) || IsNotALocalFile(url))
            {
                continue;
            }

            var reason = Unservable(url, root);
            if (reason is not null)
            {
                found.Add(new UnservableLink(link.Line + 1, url, reason));
            }
        }

        return found;
    }

    /// <summary>
    /// True for a target the browser resolves somewhere other than this server's files: an in-page fragment,
    /// a scheme-relative <c>//host</c> URL, or any URL with a scheme other than <c>file:</c>.
    /// </summary>
    private static bool IsNotALocalFile(string url)
    {
        if (url.StartsWith('#') || url.StartsWith("//", StringComparison.Ordinal))
        {
            return true;
        }

        var colon = url.IndexOf(':');
        var slash = url.IndexOfAny(['/', '?', '#']);
        var hasScheme = colon > 0 && (slash < 0 || colon < slash);
        return hasScheme && !url.StartsWith("file:", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Why <paramref name="url"/> cannot be served from <paramref name="root"/>, or null when it can.</summary>
    private static string? Unservable(string url, string root)
    {
        if (url.StartsWith("file:", StringComparison.OrdinalIgnoreCase))
        {
            return "a file: URL is never served by the review page";
        }

        if (url.StartsWith('/'))
        {
            return "a root-absolute path resolves against the review server, not the repository";
        }

        var path = url;
        var cut = path.IndexOfAny(['?', '#']);
        if (cut >= 0)
        {
            path = path[..cut];
        }

        if (path.Length == 0)
        {
            return null;
        }

        string full;
        try
        {
            full = Path.GetFullPath(Path.Combine(root, Uri.UnescapeDataString(path)));
        }
        catch (ArgumentException)
        {
            return "the path is not valid";
        }

        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        var normalizedRoot = root.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        if (!full.Equals(normalizedRoot, comparison)
            && !full.StartsWith(normalizedRoot + Path.DirectorySeparatorChar, comparison))
        {
            return "it climbs above the plan's directory, which is all the review server serves";
        }

        if (Directory.Exists(full))
        {
            return "it is a directory, and the review server does not list directories";
        }

        return File.Exists(full) ? null : "no such file";
    }
}

/// <summary>One link the review page cannot follow.</summary>
/// <param name="SourceLine">1-based line of the link.</param>
/// <param name="Target">The link target as written.</param>
/// <param name="Reason">Why the review server cannot serve it.</param>
public sealed record UnservableLink(int SourceLine, string Target, string Reason);
