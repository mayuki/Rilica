using System.Buffers.Binary;
using System.Globalization;
using System.Text;

namespace Rilica.LinuxSyscalls;

/// <summary>
/// The file by which C libraries know a time zone (TZif, RFC 9636), made of what .NET knows of the zone. Linux has one for each zone in
/// <c>/usr/share/zoneinfo</c>.
/// </summary>
internal static class TimeZoneFile
{
    private const int SecondsOfDay = 24 * 60 * 60;

    /// <summary>A kind of local time: how far it is ahead of UTC in seconds, and whether that is daylight saving time.</summary>
    private readonly record struct Kind(int Offset, bool IsDaylight);

    /// <param name="standard">What the zone's standard time is called for short (<c>EST</c>), or null for its offset.</param>
    /// <param name="daylight">The same for its daylight saving time.</param>
    public static byte[] Make(TimeZoneInfo zone, string? standard, string? daylight)
    {
        var transitions = FindTransitions(zone);
        var kinds = transitions.Select(static one => one.Kind).Distinct().ToList();
        string[] names = [.. kinds.Select(kind => (kind.IsDaylight ? daylight : standard) ?? NameOf(kind.Offset))];
        string allNames = string.Concat(names.Distinct().Select(static name => name + "\0"));

        // (what is before the first transition is of the first kind. The file begins with one for those who know only the first version of the
        // format, which has no times in it, as zic writes it)
        using var file = new MemoryStream();
        WriteHeader(transitions: 0, kinds: 1, names: 1);
        file.Write([0, 0, 0, 0, 0, 0, 0]);
        WriteHeader(transitions.Count - 1, kinds.Count, allNames.Length);
        Span<byte> number = stackalloc byte[sizeof(long)];
        foreach (var (time, _) in transitions[1..])
        {
            BinaryPrimitives.WriteInt64BigEndian(number, time);
            file.Write(number);
        }

        file.Write([.. transitions[1..].Select(one => (byte)kinds.IndexOf(one.Kind))]);
        for (int i = 0; i < kinds.Count; i++)
        {
            BinaryPrimitives.WriteInt32BigEndian(number, kinds[i].Offset);
            file.Write([.. number[..sizeof(int)], (byte)(kinds[i].IsDaylight ? 1 : 0), (byte)allNames.IndexOf(names[i] + "\0", StringComparison.Ordinal)]);
        }

        file.Write(Encoding.ASCII.GetBytes($"{allNames}\n{RuleOf(zone, standard, daylight)}\n"));
        return file.ToArray();

        void WriteHeader(int transitions, int kinds, int names)
        {
            const int ReservedBytes = 15;
            file.Write([.. "TZif2"u8, .. new byte[ReservedBytes]]);
            Span<byte> count = stackalloc byte[sizeof(int)];
            foreach (int each in (ReadOnlySpan<int>)[0, 0, 0, transitions, kinds, names])
            {
                BinaryPrimitives.WriteInt32BigEndian(count, each);
                file.Write(count);
            }
        }
    }

    /// <summary>
    /// When the zone's local time becomes another kind, in seconds since 1970, from the first kind on, which has no time. After the last one it
    /// goes by the rule (<see cref="RuleOf"/>).
    /// </summary>
    private static List<(long Time, Kind Kind)> FindTransitions(TimeZoneInfo zone)
    {
        // The rules of .NET can begin and end anywhere, and overlap: only what it says of a time is sure. No zone changes twice in a day, but for some
        // hours between two years that Windows has different rules for
        const long LastYear = 2037, Step = SecondsOfDay;
        long last = new DateTimeOffset((int)LastYear, 12, 31, 0, 0, 0, TimeSpan.Zero).ToUnixTimeSeconds();
        Kind first = KindAt(zone, 0), kind = first;
        List<(long Time, Kind Kind)> found = [(0, first)];
        bool isAlwaysThat = zone.GetAdjustmentRules().Length == 0;
        for (long time = 0; time < last && !isAlwaysThat; time += Step)
        {
            while (KindAt(zone, time + Step) != kind)
            {
                long before = time, after = time + Step;
                while (after - before > 1)
                {
                    long middle = before + ((after - before) / 2);
                    (before, after) = KindAt(zone, middle) == kind ? (middle, after) : (before, middle);
                }

                kind = KindAt(zone, after);
                found.Add((after, kind));
                time = after;
            }
        }

        // (what was before all of these is standard time to C libraries. The first of them stays also where it changes nothing: musl goes by the
        // rule alone, for all times, where there is but one)
        return found.Count == 1 && !first.IsDaylight ? found : [(long.MinValue, found.Find(static one => !one.Kind.IsDaylight).Kind), .. found];
    }

    private static Kind KindAt(TimeZoneInfo zone, long time)
    {
        var utc = DateTimeOffset.FromUnixTimeSeconds(time);
        return new((int)zone.GetUtcOffset(utc).TotalSeconds, zone.IsDaylightSavingTime(utc));
    }

    /// <summary>The rule by which the zone's local time changes from now on, as the variable <c>TZ</c> has it (<c>EST5EDT,M3.2.0,M11.1.0</c>).</summary>
    private static string RuleOf(TimeZoneInfo zone, string? standard, string? daylight)
    {
        const int LongAfter = 2100;
        var rule = zone.GetAdjustmentRules().FirstOrDefault(static rule => rule.DateStart.Year < LongAfter && rule.DateEnd.Year > LongAfter);
        int offset = (int)(zone.BaseUtcOffset + (rule?.BaseUtcOffsetDelta ?? TimeSpan.Zero)).TotalSeconds;
        string text = Quote(standard ?? NameOf(offset)) + OffsetOf(-offset);
        if (rule is null || rule.DaylightDelta == TimeSpan.Zero)
        {
            return text;
        }

        int ahead = offset + (int)rule.DaylightDelta.TotalSeconds;
        return $"{text}{Quote(daylight ?? NameOf(ahead))}{OffsetOf(-ahead)},{DayOf(rule.DaylightTransitionStart)},{DayOf(rule.DaylightTransitionEnd)}";

        // (a name with anything but letters in it is told from the offset behind it by these)
        static string Quote(string name) => name.All(char.IsAsciiLetter) ? name : $"<{name}>";
    }

    private static string DayOf(TimeZoneInfo.TransitionTime transition)
    {
        // (Windows writes the end of a day as its last millisecond)
        const int AnyCommonYear = 2023;
        int time = (int)Math.Ceiling(transition.TimeOfDay.TimeOfDay.TotalSeconds);
        string day = transition.IsFixedDateRule
            ? string.Create(CultureInfo.InvariantCulture, $"J{new DateTime(AnyCommonYear, transition.Month, Math.Min(transition.Day, DateTime.DaysInMonth(AnyCommonYear, transition.Month))).DayOfYear}")
            : string.Create(CultureInfo.InvariantCulture, $"M{transition.Month}.{transition.Week}.{(int)transition.DayOfWeek}");
        return $"{day}/{OffsetOf(time)}";
    }

    /// <summary>A time without a name of its own, as zones without one are called: <c>+09</c>, <c>-0330</c>.</summary>
    private static string NameOf(int offset)
    {
        var time = TimeSpan.FromSeconds(Math.Abs(offset));
        string minutes = time.Minutes != 0 ? $"{time.Minutes:00}" : "";
        return string.Create(CultureInfo.InvariantCulture, $"{(offset < 0 ? '-' : '+')}{(int)time.TotalHours:00}{minutes}");
    }

    /// <summary>Hours, with minutes and seconds only where there are any: <c>-9</c>, <c>3:30</c>.</summary>
    private static string OffsetOf(int seconds)
    {
        var time = TimeSpan.FromSeconds(Math.Abs(seconds));
        string rest = time.Seconds != 0 ? $":{time.Minutes:00}:{time.Seconds:00}" : time.Minutes != 0 ? $":{time.Minutes:00}" : "";
        return string.Create(CultureInfo.InvariantCulture, $"{(seconds < 0 ? "-" : "")}{(int)time.TotalHours}{rest}");
    }
}
