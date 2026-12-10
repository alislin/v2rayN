using v2rayN.CliProtocol;

namespace v2rayN.LocalApi.Tests;

/// <summary>
/// ScheduleSpec unit tests (cli-fork-spec §4.5 / §7): the auto-run interval bounds
/// (default 30, boundaries 5 and 1440, out-of-range rejected) and the ISO-8601 duration
/// parsing used by `auto schedule status`. Pure functions, no scheduled-task interaction.
/// </summary>
public class ScheduleSpecTests
{
    [Test]
    public async Task DefaultInterval_IsWithinBounds()
    {
        await Assert.That(ScheduleSpec.DefaultIntervalMinutes).IsEqualTo(30);
        await Assert.That(ScheduleSpec.IsValidIntervalMinutes(ScheduleSpec.DefaultIntervalMinutes)).IsTrue();
    }

    [Test]
    public async Task IntervalBoundaries_AreAccepted()
    {
        await Assert.That(ScheduleSpec.IsValidIntervalMinutes(ScheduleSpec.MinIntervalMinutes)).IsTrue();
        await Assert.That(ScheduleSpec.IsValidIntervalMinutes(ScheduleSpec.MaxIntervalMinutes)).IsTrue();
        await Assert.That(ScheduleSpec.MinIntervalMinutes).IsEqualTo(5);
        await Assert.That(ScheduleSpec.MaxIntervalMinutes).IsEqualTo(1440);
    }

    [Test]
    public async Task OutOfRangeIntervals_AreRejected()
    {
        await Assert.That(ScheduleSpec.IsValidIntervalMinutes(ScheduleSpec.MinIntervalMinutes - 1)).IsFalse();
        await Assert.That(ScheduleSpec.IsValidIntervalMinutes(ScheduleSpec.MaxIntervalMinutes + 1)).IsFalse();
        await Assert.That(ScheduleSpec.IsValidIntervalMinutes(0)).IsFalse();
        await Assert.That(ScheduleSpec.IsValidIntervalMinutes(-30)).IsFalse();
        await Assert.That(ScheduleSpec.IsValidIntervalMinutes(int.MaxValue)).IsFalse();
        await Assert.That(ScheduleSpec.IsValidIntervalMinutes(int.MinValue)).IsFalse();
    }

    [Test]
    public async Task IsoDuration_ParsesWholeMinutes()
    {
        await AssertMinutes("PT30M", 30);
        await AssertMinutes("PT5M", 5);
        await AssertMinutes("PT1440M", 1440);
        await AssertMinutes("PT1H", 60);
        await AssertMinutes("PT1H30M", 90);
        await AssertMinutes("P1D", 1440);
        await AssertMinutes("P1DT2H", 1560);
        await AssertMinutes("pt30m", 30);   // case-insensitive
        await AssertMinutes("P0D", 0);
    }

    [Test]
    public async Task IsoDuration_RejectsMalformedOrSubMinuteValues()
    {
        await Assert.That(ScheduleSpec.TryParseIsoDurationMinutes(null, out _)).IsFalse();
        await Assert.That(ScheduleSpec.TryParseIsoDurationMinutes("", out _)).IsFalse();
        await Assert.That(ScheduleSpec.TryParseIsoDurationMinutes("PT", out _)).IsFalse();
        await Assert.That(ScheduleSpec.TryParseIsoDurationMinutes("PT30", out _)).IsFalse();   // missing unit
        await Assert.That(ScheduleSpec.TryParseIsoDurationMinutes("PT90S", out _)).IsFalse();  // sub-minute
        await Assert.That(ScheduleSpec.TryParseIsoDurationMinutes("30M", out _)).IsFalse();    // missing P
        await Assert.That(ScheduleSpec.TryParseIsoDurationMinutes("PT30X", out _)).IsFalse();  // unknown unit
        await Assert.That(ScheduleSpec.TryParseIsoDurationMinutes("M30", out _)).IsFalse();    // number first
        await Assert.That(ScheduleSpec.TryParseIsoDurationMinutes("banana", out _)).IsFalse();
    }

    [Test]
    public async Task IsoDuration_HugeSegmentsRejectWithoutOverflow()
    {
        // Segment wider than int.MaxValue: int.TryParse rejects it.
        await Assert.That(ScheduleSpec.TryParseIsoDurationMinutes("PT99999999999999M", out _)).IsFalse();

        // Two huge second segments would overflow an int accumulator on the checked build;
        // the long accumulator must turn this into a plain false instead of a crash.
        await Assert.That(ScheduleSpec.TryParseIsoDurationMinutes("PT2147483647S2147483647S", out _)).IsFalse();

        // Two huge minute segments exceed the representable minute total.
        await Assert.That(ScheduleSpec.TryParseIsoDurationMinutes("PT2147483647M2147483647M", out _)).IsFalse();
    }

    [Test]
    public async Task IsoDuration_TrailingTimeMarkerIsLenientByDesign()
    {
        // "P1DT" (dangling T without time components) is accepted as 1440 minutes —
        // locked here as intentional leniency.
        await AssertMinutes("P1DT", 1440);
    }

    private static async Task AssertMinutes(string iso, int expected)
    {
        var parsed = ScheduleSpec.TryParseIsoDurationMinutes(iso, out var minutes);
        await Assert.That(parsed).IsTrue();
        await Assert.That(minutes).IsEqualTo(expected);
    }
}
