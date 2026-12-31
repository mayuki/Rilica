using System.Globalization;
using System.Text;
using Rilica.TestSupport;

namespace Rilica.LinuxSyscalls.Tests;

/// <summary>The files of time zones that the host makes of what .NET knows: a C library reads the same times from them.</summary>
public sealed class TimeZoneFileTests(TimeZoneFileTests.CompiledZones program) : IClassFixture<TimeZoneFileTests.CompiledZones>
{
    private const string Program =
        """
        #include <stdio.h>
        #include <stdlib.h>
        #include <time.h>

        int main(int count, char **arguments)
        {
            for (int i = 1; i < count; i++)
            {
                setenv("TZ", arguments[i], 1);
                tzset();
                time_t wrong = 0;
                for (time_t time = -100 * 86400L; time < 4200000000; time += 9 * 86400 + 12345)
                {
                    struct tm *local = localtime(&time);
                    printf("%ld %ld %d %s\n", (long)time, local->tm_gmtoff, local->tm_isdst, local->tm_zone);
                    wrong += mktime(local) != time;
                }

                printf("%s %s %ld\n", tzname[0], tzname[1], (long)wrong);
            }

            return 0;
        }
        """;

    public sealed class CompiledZones : IDisposable
    {
        private readonly CompiledProgram _compiled = LinuxProgram.BuildHosted(Program);

        public HostedProgram Hosted => LinuxProgram.HostedIn(_compiled);

        public void Dispose() => _compiled.Dispose();
    }

    private static readonly TimeOnly s_two = new(2, 0), s_three = new(3, 0);

    private static TimeZoneInfo.TransitionTime At(TimeOnly time, int month, int week, DayOfWeek day = DayOfWeek.Sunday) =>
        TimeZoneInfo.TransitionTime.CreateFloatingDateRule(DateTime.MinValue + time.ToTimeSpan(), month, week, day);

    private static TimeZoneInfo.AdjustmentRule Rule(int from, int to, TimeZoneInfo.TransitionTime begin, TimeZoneInfo.TransitionTime end, double offset = 0, double ahead = 1) =>
        TimeZoneInfo.AdjustmentRule.CreateAdjustmentRule(
            from == 1 ? DateTime.MinValue.Date : new DateTime(from, 1, 1), to == 9999 ? DateTime.MaxValue.Date : new DateTime(to, 12, 31),
            TimeSpan.FromHours(ahead), begin, end, TimeSpan.FromHours(offset));

    private static TimeZoneInfo Zone(double offset, params TimeZoneInfo.AdjustmentRule[] rules) =>
        TimeZoneInfo.CreateCustomTimeZone("zone", TimeSpan.FromHours(offset), null, null, null, rules);

    /// <summary>Zones as Windows has them, whose rules hold for years.</summary>
    public static TheoryData<string, string> Zones => new()
    {
        { "always the same", "JST-9" },
        { "without a name", "<+0545>-5:45" },
        { "with rules that change", "EST5EDT4,M3.2.0/2,M11.1.0/2" },
        { "in the south", "AEST-10AEDT-11,M10.1.0/2,M4.1.0/3" },
        { "until the end of a day", "<+02>-2<+03>-3,M3.5.4/24,M10.5.5/1" },
        { "on days of the year", "<-0330>3:30<-0230>2:30,J60/2,J305/2" },
        { "that became another", "MSK-3" },
        { "ahead by half an hour", "<+1030>-10:30<+11>-11,M10.1.0/2,M4.1.0/2" },
    };

    private static (TimeZoneInfo Zone, string? Standard, string? Daylight) Find(string name) => name switch
    {
        "always the same" => (Zone(9), "JST", null),
        "without a name" => (Zone(5.75), null, null),
        "with rules that change" => (Zone(-5, Rule(1, 2006, At(s_two, 4, 1), At(s_two, 10, 5)), Rule(2007, 9999, At(s_two, 3, 2), At(s_two, 11, 1))), "EST", "EDT"),
        "in the south" => (Zone(10, Rule(1, 9999, At(s_two, 10, 1), At(s_three, 4, 1))), "AEST", "AEDT"),
        "until the end of a day" => (Zone(2, Rule(1, 9999, At(new(23, 59, 59, 999), 3, 5, DayOfWeek.Thursday), At(new(1, 0), 10, 5, DayOfWeek.Friday))), null, null),
        "on days of the year" => (Zone(-3.5, Rule(1, 9999,
            TimeZoneInfo.TransitionTime.CreateFixedDateRule(DateTime.MinValue.AddHours(2), 3, 1),
            TimeZoneInfo.TransitionTime.CreateFixedDateRule(DateTime.MinValue.AddHours(2), 11, 1))), null, null),
        "that became another" => (Zone(3, Rule(1, 2010, At(s_two, 3, 5), At(s_three, 10, 5)), Rule(2012, 2013, At(s_two, 1, 1), At(s_two, 1, 2), offset: 1, ahead: 0)), "MSK", null),
        "ahead by half an hour" => (Zone(10.5, Rule(1, 9999, At(s_two, 10, 1), At(s_two, 4, 1), ahead: 0.5)), null, null),
        _ => throw new ArgumentOutOfRangeException(nameof(name)),
    };

    [Theory]
    [MemberData(nameof(Zones))]
    public async Task ACLibraryReadsTheSameTimes(string name, string rule)
    {
        var (zone, standard, daylight) = Find(name);
        byte[] file = TimeZoneFile.Make(zone, standard, daylight);
        Assert.EndsWith($"\n{rule}\n", Encoding.ASCII.GetString(file), StringComparison.Ordinal);
        await AssertSameTimes([(zone, file)]);
    }

    [Fact]
    public async Task AllZonesOfWindowsAreRead()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "Linux and macOS have files of their own, with more in them than .NET tells.");
        await AssertSameTimes([.. TimeZoneInfo.GetSystemTimeZones().Select(static zone => (zone, TimeZoneFile.Make(zone, null, null)))]);
    }

    /// <summary>
    /// A user of Windows can turn off that the clock is changed for daylight saving time. .NET tells of such a zone so, and its time is not that of the
    /// place by whose name a program finds the zone as it is.
    /// </summary>
    [Fact]
    public void AZoneWithoutItsDaylightSavingTimeIsThatOfNoPlace()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "Linux and macOS have files of their own.");
        const string Id = "Eastern Standard Time";
        Assert.Equal("localtime", WindowsTimeZones.NameOf(TimeZoneInfo.CreateCustomTimeZone(Id, TimeSpan.FromHours(-5), null, null)));
        Assert.SkipUnless(WindowsTimeZones.Names.Contains("Asia/Tokyo"), "This Windows does not know the names.");
        Assert.Equal("America/New_York", WindowsTimeZones.NameOf(TimeZoneInfo.FindSystemTimeZoneById(Id)));
        Assert.Equal("Asia/Tokyo", WindowsTimeZones.NameOf(TimeZoneInfo.FindSystemTimeZoneById("Tokyo Standard Time")));
    }

    private sealed class ZoneFiles((TimeZoneInfo Zone, byte[] File)[] zones) : CustomFileSystem
    {
        internal override bool FilesStayAsTheyAre => true;

        private byte[]? Find(string path) => int.TryParse(path[1..], CultureInfo.InvariantCulture, out int i) ? zones[i].File : null;

        protected override ProgramFileInfo? GetInfo(string path) => Find(path) is { } file ? new() { Length = file.Length } : null;

        protected override IEnumerable<string> GetNames(string path) => [];

        protected override Stream OpenFile(string path, FileAccess access) => new MemoryStream(Find(path)!, writable: false);
    }

    private async Task AssertSameTimes((TimeZoneInfo Zone, byte[] File)[] zones)
    {
        var output = new MemoryStream();
        var options = new ProgramOptions { StandardOutput = output, Arguments = [.. Enumerable.Range(0, zones.Length).Select(static i => $"/zones/{i}")] };
        options.Mounts["/zones"] = new ZoneFiles(zones);
        Assert.Equal(0, await program.Hosted.RunAsync(options, TestContext.Current.CancellationToken));
        string[] lines = Encoding.UTF8.GetString(output.ToArray()).ReplaceLineEndings("\n").Split('\n');
        int at = 0;
        foreach (var (zone, _) in zones)
        {
            for (; lines[at].Split(' ') is [var time, var offset, var isDaylight, var name]; at++)
            {
                var utc = DateTimeOffset.FromUnixTimeSeconds(long.Parse(time, CultureInfo.InvariantCulture));
                if (utc.Year < 1970)
                {
                    // (what was before is standard time to C libraries)
                    continue;
                }

                string expected = $"{zone.Id} {utc:u} {(int)zone.GetUtcOffset(utc).TotalSeconds} {(zone.IsDaylightSavingTime(utc) ? 1 : 0)}";
                Assert.Equal(expected, $"{zone.Id} {utc:u} {offset} {isDaylight}");
                Assert.NotEmpty(name);
            }

            // (every time is found again by its local time)
            Assert.EndsWith(" 0", lines[at++], StringComparison.Ordinal);
        }
    }
}
