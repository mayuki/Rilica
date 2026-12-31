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
    // (what is here runs once in most programs, by code that .NET compiles first: so only with lists and arrays that it has compiled already)

    /// <param name="standard">What the zone's standard time is called for short (<c>EST</c>), or null for its offset.</param>
    /// <param name="daylight">The same for its daylight saving time.</param>
    public static byte[] Make(TimeZoneInfo zone, string? standard, string? daylight)
    {
        var (times, kindsOfTimes) = FindTransitions(zone);
        var kinds = new List<int>();
        var placesOfNames = new List<int>();
        string names = "";
        foreach (int kind in kindsOfTimes)
        {
            if (kinds.Contains(kind))
            {
                continue;
            }

            string name = ((IsDaylight(kind) ? daylight : standard) ?? NameOf(OffsetOfKind(kind))) + "\0";
            int place = names.IndexOf(name, StringComparison.Ordinal);
            if (place < 0)
            {
                place = names.Length;
                names += name;
            }

            kinds.Add(kind);
            placesOfNames.Add(place);
        }

        // (what is before the first transition is of the first kind. The file begins with one for those who know only the first version of the
        // format, which has no times in it, as zic writes it)
        using var file = new MemoryStream();
        WriteHeader(transitions: 0, kinds: 1, names: 1);
        file.Write(new byte[7]);
        WriteHeader(times.Count, kinds.Count, names.Length);
        foreach (long time in times)
        {
            WriteNumber((int)(time >> 32));
            WriteNumber((int)time);
        }

        for (int i = 1; i < kindsOfTimes.Count; i++)
        {
            file.WriteByte((byte)kinds.IndexOf(kindsOfTimes[i]));
        }

        for (int i = 0; i < kinds.Count; i++)
        {
            WriteNumber(OffsetOfKind(kinds[i]));
            file.WriteByte(IsDaylight(kinds[i]) ? (byte)1 : (byte)0);
            file.WriteByte((byte)placesOfNames[i]);
        }

        file.Write(Encoding.ASCII.GetBytes($"{names}\n{RuleOf(zone, standard, daylight)}\n"));
        return file.ToArray();

        void WriteHeader(int transitions, int kinds, int names)
        {
            const int ReservedBytes = 15, UnusedNumbers = 3;
            file.Write("TZif2"u8);
            file.Write(new byte[ReservedBytes + (UnusedNumbers * sizeof(int))]);
            WriteNumber(transitions);
            WriteNumber(kinds);
            WriteNumber(names);
        }

        void WriteNumber(int number)
        {
            Span<byte> bytes = stackalloc byte[sizeof(int)];
            BinaryPrimitives.WriteInt32BigEndian(bytes, number);
            file.Write(bytes);
        }
    }

    /// <summary>
    /// When the zone's local time becomes another kind, in seconds since 1970, and which: the first kind has no time. After the last one it goes by
    /// the rule (<see cref="RuleOf"/>).
    /// </summary>
    private static (List<long> Times, List<int> Kinds) FindTransitions(TimeZoneInfo zone)
    {
        // The rules of .NET can begin and end anywhere, and overlap: only what it says of a time is sure, and here where to ask
        int first = KindAt(zone, 0), last = first;
        List<long> times = [0];
        List<int> kinds = [first];
        foreach (long time in FindTimesOfRules(zone))
        {
            if (time > 0 && KindAt(zone, time) is var kind && kind != last)
            {
                times.Add(time);
                kinds.Add(last = kind);
            }
        }

        // (what was before all of these is standard time to C libraries. The first of them stays also where it changes nothing: musl goes by the
        // rule alone, for all times, where there is but one)
        if (times.Count == 1 && !IsDaylight(first))
        {
            return ([], kinds);
        }

        int standard = 0;
        while (standard < kinds.Count - 1 && IsDaylight(kinds[standard]))
        {
            standard++;
        }

        kinds.Insert(0, kinds[standard]);
        return (times, kinds);
    }

    /// <summary>The times at which another kind of time may begin, in their order: where a rule says so, where it begins and ends, and with a year.</summary>
    private static List<long> FindTimesOfRules(TimeZoneInfo zone)
    {
        const int FirstYear = 1970, LastYear = 2037;
        var times = new List<long>();
        foreach (var rule in zone.GetAdjustmentRules())
        {
            // (each is told in local time, before or after the change. .NET itself begins some years with those of UTC)
            var standard = zone.BaseUtcOffset + rule.BaseUtcOffsetDelta;
            TimeSpan[] offsets = [TimeSpan.Zero, zone.BaseUtcOffset, standard, standard + rule.DaylightDelta];
            for (int year = Math.Max(rule.DateStart.Year, FirstYear); year <= Math.Min(rule.DateEnd.Year, LastYear); year++)
            {
                Add(new(year, 1, 1), offsets);
                Add(new(year + 1, 1, 1), offsets);
                Add(TimeOf(rule.DaylightTransitionStart, year), offsets);
                Add(TimeOf(rule.DaylightTransitionEnd, year), offsets);
            }

            Add(rule.DateStart, offsets);
            Add(rule.DateEnd.Year < LastYear ? rule.DateEnd.AddDays(1) : rule.DateEnd, offsets);
        }

        times.Sort();
        return times;

        void Add(DateTime local, TimeSpan[] offsets)
        {
            foreach (var offset in offsets)
            {
                // (Windows writes the end of a day as its last millisecond)
                if (local.Year is >= FirstYear and <= LastYear + 1)
                {
                    times.Add((long)Math.Ceiling((local - DateTime.UnixEpoch - offset).TotalSeconds));
                }
            }
        }
    }

    /// <summary>The local time at which a rule changes the time in a year.</summary>
    private static DateTime TimeOf(TimeZoneInfo.TransitionTime transition, int year)
    {
        const int DaysOfWeek = 7;
        int days = DateTime.DaysInMonth(year, transition.Month), day = Math.Min(transition.Day, days);
        if (!transition.IsFixedDateRule)
        {
            int first = 1 + (((int)transition.DayOfWeek - (int)new DateTime(year, transition.Month, 1).DayOfWeek + DaysOfWeek) % DaysOfWeek);
            day = first + ((transition.Week - 1) * DaysOfWeek);
            day -= day > days ? DaysOfWeek : 0;
        }

        return new DateTime(year, transition.Month, day) + transition.TimeOfDay.TimeOfDay;
    }

    /// <summary>The kind of the local time at a time: how far it is ahead of UTC in seconds, and in the lowest bit whether that is daylight saving time.</summary>
    private static int KindAt(TimeZoneInfo zone, long time)
    {
        var utc = DateTimeOffset.FromUnixTimeSeconds(time);
        return ((int)zone.GetUtcOffset(utc).TotalSeconds << 1) | (zone.IsDaylightSavingTime(utc) ? 1 : 0);
    }

    private static int OffsetOfKind(int kind) => kind >> 1;

    private static bool IsDaylight(int kind) => (kind & 1) != 0;

    /// <summary>The rule by which the zone's local time changes from now on, as the variable <c>TZ</c> has it (<c>EST5EDT,M3.2.0,M11.1.0</c>).</summary>
    private static string RuleOf(TimeZoneInfo zone, string? standard, string? daylight)
    {
        const int LongAfter = 2100;
        var rule = Array.Find(zone.GetAdjustmentRules(), static rule => rule.DateStart.Year < LongAfter && rule.DateEnd.Year > LongAfter);
        int offset = (int)(zone.BaseUtcOffset + (rule?.BaseUtcOffsetDelta ?? TimeSpan.Zero)).TotalSeconds;
        string text = Quote(standard ?? NameOf(offset)) + OffsetOf(-offset);
        if (rule is null || rule.DaylightDelta == TimeSpan.Zero || !zone.SupportsDaylightSavingTime)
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
