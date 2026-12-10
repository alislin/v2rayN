using v2rayN.CliProtocol;

namespace v2rayN.LocalApi.Tests;

/// <summary>
/// PathEntry unit tests (cli-fork-spec §4.5 / §7): raw splitting, entry normalization
/// (spaces, trailing separators, case) and containment (hit / miss / partial-prefix guard).
/// Pure functions, no registry access.
/// </summary>
public class PathEntryTests
{
    private static readonly string[] Entries =
    [
        @"C:\tools\v2rayN",
        @"D:\bin\",
        "%USERPROFILE%\bin",
        "  C:/mixed/slashes/  "
    ];

    [Test]
    public async Task Normalize_TrimsSpacesAndTrailingSeparators()
    {
        await Assert.That(PathEntry.Normalize(@"C:\tools\v2rayN\")).IsEqualTo(@"C:\tools\v2rayN");
        await Assert.That(PathEntry.Normalize("C:/tools/v2rayN/")).IsEqualTo("C:/tools/v2rayN");
        await Assert.That(PathEntry.Normalize(@"  C:\tools\v2rayN  ")).IsEqualTo(@"C:\tools\v2rayN");
        await Assert.That(PathEntry.Normalize(@"C:\tools\v2rayN\\\")).IsEqualTo(@"C:\tools\v2rayN");
    }

    [Test]
    public async Task Normalize_EmptyAndSeparatorOnlyEntriesCollapseToEmpty()
    {
        await Assert.That(PathEntry.Normalize(null)).IsEqualTo("");
        await Assert.That(PathEntry.Normalize("   ")).IsEqualTo("");
        await Assert.That(PathEntry.Normalize("\\")).IsEqualTo("");
        await Assert.That(PathEntry.Normalize("///")).IsEqualTo("");
    }

    [Test]
    public async Task Split_DropsEmptyEntriesAndKeepsVariables()
    {
        await Assert.That(PathEntry.Split(null)).IsEmpty();
        await Assert.That(PathEntry.Split("  ;  ")).IsEmpty();

        var entries = PathEntry.Split(@"C:\a;;C:\b;;;");
        await Assert.That(entries.Count).IsEqualTo(2);
        await Assert.That(entries[0]).IsEqualTo(@"C:\a");
        await Assert.That(entries[1]).IsEqualTo(@"C:\b");

        // %VAR% survives verbatim — no expansion in the pure helpers.
        await Assert.That(PathEntry.Split("%APPDATA%;C:\\x")[0]).IsEqualTo("%APPDATA%");
    }

    [Test]
    public async Task Contains_IsCaseInsensitiveAndTrailingSlashTolerant()
    {
        await Assert.That(PathEntry.Contains(Entries, @"c:\TOOLS\v2rayn\")).IsTrue();
        await Assert.That(PathEntry.Contains(Entries, @"d:\bin")).IsTrue();
        await Assert.That(PathEntry.Contains(Entries, @"C:\mixed\slashes")).IsTrue();
    }

    [Test]
    public async Task Contains_MissAndPartialPrefixMustNotMatch()
    {
        // Full misses.
        await Assert.That(PathEntry.Contains(Entries, @"C:\elsewhere")).IsFalse();

        // Prefix of an existing entry is NOT a hit.
        await Assert.That(PathEntry.Contains(Entries, @"C:\tools")).IsFalse();

        // Existing entry as prefix of the query is NOT a hit either.
        await Assert.That(PathEntry.Contains(Entries, @"C:\tools\v2rayN-extras")).IsFalse();

        // Empty query never matches.
        await Assert.That(PathEntry.Contains(Entries, "")).IsFalse();
        await Assert.That(PathEntry.Contains(Entries, @" \\ ")).IsFalse();
    }

    [Test]
    public async Task AppendEntry_AppendsWithSeparator()
    {
        var updated = PathEntry.AppendEntry(@"C:\a;C:\b", @"C:\new\dir");
        await Assert.That(updated).IsEqualTo(@"C:\a;C:\b;C:\new\dir");
    }

    [Test]
    public async Task AppendEntry_IsIdempotentAndNeverRewritesRawContent()
    {
        var raw = @"C:\a;%USERPROFILE%\bin;C:\b;";
        var once = PathEntry.AppendEntry(raw, @"C:\tools\v2rayN");
        await Assert.That(once).IsEqualTo(raw.TrimEnd(';') + @";C:\tools\v2rayN");

        // Second append: already present → byte-identical, %VAR% untouched.
        var twice = PathEntry.AppendEntry(once, @"c:\TOOLS\V2RAYN\");
        await Assert.That(twice).IsEqualTo(once);

        await Assert.That(PathEntry.AppendEntry(raw, @"C:\a")).IsEqualTo(raw);
    }

    [Test]
    public async Task AppendEntry_EmptyRawYieldsJustTheDirectory()
    {
        await Assert.That(PathEntry.AppendEntry(null, @"C:\x\y")).IsEqualTo(@"C:\x\y");
        await Assert.That(PathEntry.AppendEntry("", @"C:\x\y")).IsEqualTo(@"C:\x\y");
        await Assert.That(PathEntry.AppendEntry("", @"C:\x\y\")).IsEqualTo(@"C:\x\y");
    }

    [Test]
    public async Task AppendEntry_EmptyDirectoryReturnsRawUntouched()
    {
        // A directory that normalizes to nothing must never perturb the raw text.
        await Assert.That(PathEntry.AppendEntry(@"C:\a;C:\b", "")).IsEqualTo(@"C:\a;C:\b");
        await Assert.That(PathEntry.AppendEntry(@"C:\a;C:\b;", "  ")).IsEqualTo(@"C:\a;C:\b;");
        await Assert.That(PathEntry.AppendEntry(@"C:\a", @" \\ ")).IsEqualTo(@"C:\a");
    }
}
