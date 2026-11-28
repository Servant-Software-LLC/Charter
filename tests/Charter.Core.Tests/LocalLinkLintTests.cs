using System.IO;
using System.Linq;
using Charter.Core;
using Xunit;

namespace Charter.Core.Tests;

/// <summary>Charter #273: the review page cannot follow a local link outside the plan's directory.</summary>
public sealed class LocalLinkLintTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "charter-lint-" + Guid.NewGuid().ToString("N"));

    public LocalLinkLintTests()
    {
        Directory.CreateDirectory(Path.Combine(_dir, "sub"));
        File.WriteAllText(Path.Combine(_dir, "other.md"), "x");
        File.WriteAllText(Path.Combine(_dir, "sub", "img.png"), "x");
    }

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    [Fact]
    public void ServableAndWebLinks_AreNotReported()
    {
        const string markdown = "[a](other.md) [b](./sub/img.png#x) ![c](sub/img.png) [d](https://example.com/x.md) "
            + "[e](mailto:a@b.c) [f](#heading) [g](//cdn.example.com/x) [h](other.md?x=1)\n";
        Assert.Empty(LocalLinkLint.Find(markdown, _dir));
    }

    [Fact]
    public void UnservableLocalLinks_AreReportedWithLineAndReason()
    {
        const string markdown = "# Plan\n\n[up](../decisions/0002-foo.md)\n\n[abs](/docs/x.md) [file](file:///tmp/x.md)\n\n"
            + "[gone](missing.md) [dir](sub/)\n";
        var found = LocalLinkLint.Find(markdown, _dir);

        Assert.Equal(
            new[] { "../decisions/0002-foo.md", "/docs/x.md", "file:///tmp/x.md", "missing.md", "sub/" },
            found.Select(link => link.Target));
        Assert.Equal(3, found[0].SourceLine);
        Assert.Contains("climbs above", found[0].Reason);
        Assert.Equal(7, found[3].SourceLine);
        Assert.Equal("no such file", found[3].Reason);
    }

    [Fact]
    public void ReferenceStyleLinks_AreChecked()
    {
        const string markdown = "See [the decision][d].\n\n[d]: ../decisions/x.md\n";
        Assert.Single(LocalLinkLint.Find(markdown, _dir));
    }
}
