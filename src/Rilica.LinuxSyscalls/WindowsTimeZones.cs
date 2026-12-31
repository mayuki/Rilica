using System.Collections.Concurrent;
using System.Runtime.InteropServices;

namespace Rilica.LinuxSyscalls;

/// <summary>
/// The time zones of Windows by the names that they have everywhere else (<c>Asia/Tokyo</c> for <c>Tokyo Standard Time</c>). Windows itself knows
/// these in its copy of ICU, which is asked directly: .NET does not ask it for a program without cultures, as most of these are.
/// </summary>
internal static unsafe partial class WindowsTimeZones
{
    /// <summary>What the zone of the local time is found by where nobody knows its name.</summary>
    public const string Local = "localtime";

    /// <summary>Whether there is a copy of ICU that is Windows' own. (Wine has none.)</summary>
    private static readonly bool s_isThere = OperatingSystem.IsWindows() && NativeLibrary.TryLoad(Icu, typeof(WindowsTimeZones).Assembly, DllImportSearchPath.System32, out _);

    private static readonly Lazy<string[]> s_names = new(FindNames);
    private static readonly ConcurrentDictionary<string, byte[]> s_files = new(StringComparer.Ordinal);

    /// <summary>The name of the zone of the local time.</summary>
    public static string NameOfLocal { get; } = OperatingSystem.IsWindows() && NameOf(TimeZoneInfo.Local.Id) is { } name ? name : Local;

    /// <summary>The names of all zones that have a file (<see cref="FileOf"/>).</summary>
    public static IReadOnlyList<string> Names => s_names.Value;

    /// <summary>What Linux has in the file of a zone, or null for a name that is no zone's.</summary>
    public static byte[]? FileOf(string name)
    {
        if (s_files.TryGetValue(name, out byte[]? file))
        {
            return file;
        }

        // (the name of the local time's may be one that several zones of Windows' have. Its rules are the user's)
        var zone = name == Local || name == NameOfLocal ? TimeZoneInfo.Local
            : name is "UTC" or "Etc/UTC" ? TimeZoneInfo.Utc
            : IdOf(name) is { } id && TimeZoneInfo.TryFindSystemTimeZoneById(id, out var found) ? found
            : null;
        if (zone is null)
        {
            return null;
        }

        var (standard, daylight) = ShortNamesOf(zone.Id);
        return s_files.GetOrAdd(name, TimeZoneFile.Make(zone, standard, daylight));
    }

    /// <summary>
    /// What a zone's times are called for short, which Windows does not know: null for a zone whose times have no such name, but are called by
    /// their offsets everywhere.
    /// </summary>
    private static (string? Standard, string? Daylight) ShortNamesOf(string id) => id switch
    {
        "UTC" => ("UTC", null),
        "GMT Standard Time" => ("GMT", "BST"),
        "Greenwich Standard Time" => ("GMT", null),
        "Romance Standard Time" or "W. Europe Standard Time" or "Central Europe Standard Time" or "Central European Standard Time" => ("CET", "CEST"),
        "E. Europe Standard Time" or "FLE Standard Time" or "GTB Standard Time" or "Kaliningrad Standard Time" or "Libya Standard Time"
            or "Egypt Standard Time" or "Middle East Standard Time" or "West Bank Standard Time" => ("EET", "EEST"),
        "Israel Standard Time" => ("IST", "IDT"),
        "Russian Standard Time" or "Volgograd Standard Time" => ("MSK", null),
        "South Africa Standard Time" => ("SAST", null),
        "Namibia Standard Time" or "Sudan Standard Time" or "South Sudan Standard Time" => ("CAT", null),
        "E. Africa Standard Time" => ("EAT", null),
        "W. Central Africa Standard Time" => ("WAT", null),
        "Pakistan Standard Time" => ("PKT", null),
        "India Standard Time" => ("IST", null),
        "China Standard Time" or "Taipei Standard Time" => ("CST", null),
        "Tokyo Standard Time" => ("JST", null),
        "Korea Standard Time" or "North Korea Standard Time" => ("KST", null),
        "W. Australia Standard Time" => ("AWST", null),
        "AUS Central Standard Time" or "Cen. Australia Standard Time" => ("ACST", "ACDT"),
        "AUS Eastern Standard Time" or "E. Australia Standard Time" or "Tasmania Standard Time" => ("AEST", "AEDT"),
        "New Zealand Standard Time" => ("NZST", "NZDT"),
        "Hawaiian Standard Time" => ("HST", null),
        "Aleutian Standard Time" => ("HST", "HDT"),
        "Alaskan Standard Time" => ("AKST", "AKDT"),
        "Pacific Standard Time" or "Pacific Standard Time (Mexico)" => ("PST", "PDT"),
        "Mountain Standard Time" or "US Mountain Standard Time" or "Yukon Standard Time" or "Mountain Standard Time (Mexico)" => ("MST", "MDT"),
        "Central Standard Time" or "Central Standard Time (Mexico)" or "Canada Central Standard Time" or "Central America Standard Time" => ("CST", "CDT"),
        "Eastern Standard Time" or "Eastern Standard Time (Mexico)" or "US Eastern Standard Time" or "Haiti Standard Time"
            or "Turks And Caicos Standard Time" => ("EST", "EDT"),
        "Cuba Standard Time" => ("CST", "CDT"),
        "Atlantic Standard Time" => ("AST", "ADT"),
        "Newfoundland Standard Time" => ("NST", "NDT"),
        _ => (null, null),
    };

    // ---- What Windows' copy of ICU knows (icu.h; since Windows 10 version 1903 and Windows Server 2022) ----

    private const string Icu = "icu.dll";
    private const int LongestName = 128;

    /// <summary>The name of a zone of Windows', by the place in it that most people live in.</summary>
    private static string? NameOf(string id)
    {
        int error = 0;
        char* name = stackalloc char[LongestName];
        int length = s_isThere ? ucal_getTimeZoneIDForWindowsID(id, id.Length, null, name, LongestName, &error) : 0;
        return length > 0 && error <= 0 ? new(name, 0, length) : null;
    }

    /// <summary>The zone of Windows' that a name is of, or null where Windows has none for it.</summary>
    private static string? IdOf(string name)
    {
        int error = 0;
        char* id = stackalloc char[LongestName];
        int length = s_isThere ? ucal_getWindowsTimeZoneID(name, name.Length, id, LongestName, &error) : 0;
        return length > 0 && error <= 0 ? new(id, 0, length) : null;
    }

    private static string[] FindNames()
    {
        const int AnyZone = 0;
        var names = new List<string> { Local, NameOfLocal, "UTC", "Etc/UTC" };
        int error = 0;
        nint all = s_isThere ? ucal_openTimeZoneIDEnumeration(AnyZone, null, null, &error) : 0;
        if (all != 0)
        {
            int length;
            while (uenum_unext(all, &length, &error) is var name && name != null && error <= 0)
            {
                names.Add(new(name, 0, length));
            }

            uenum_close(all);
        }

        return [.. names.Distinct().Where(static name => name is Local or "UTC" or "Etc/UTC" || name == NameOfLocal || IdOf(name) is not null)];
    }

    [LibraryImport(Icu, StringMarshalling = StringMarshalling.Utf16)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static partial int ucal_getTimeZoneIDForWindowsID(string id, int length, byte* region, char* name, int size, int* error);

    [LibraryImport(Icu, StringMarshalling = StringMarshalling.Utf16)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static partial int ucal_getWindowsTimeZoneID(string name, int length, char* id, int size, int* error);

    [LibraryImport(Icu)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static partial nint ucal_openTimeZoneIDEnumeration(int kind, byte* region, int* offset, int* error);

    [LibraryImport(Icu)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static partial char* uenum_unext(nint names, int* length, int* error);

    [LibraryImport(Icu)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static partial void uenum_close(nint names);
}

/// <summary>
/// The <c>/usr</c> of a system that keeps its time zones elsewhere (<see cref="WindowsTimeZones"/>): <c>/usr/share/zoneinfo</c>, and nothing else.
/// </summary>
internal sealed class TimeZoneFileSystem : CustomFileSystem
{
    /// <summary>Where a program finds the file of a zone.</summary>
    public const string Directory = "/usr/share/zoneinfo/";

    private const string OnTheWay = "/share", InHere = "/share/zoneinfo";

    internal override bool FilesStayAsTheyAre => true;

    /// <summary>The name of a zone, or the beginning of some, by a path in this file system; or null.</summary>
    private static string? NameAt(string path) => path.StartsWith(InHere + "/", StringComparison.Ordinal) ? path[(InHere.Length + 1)..] : null;

    protected override ProgramFileInfo? GetInfo(string path) =>
        path is OnTheWay or InHere ? new() { IsDirectory = true }
        : NameAt(path) is not { } name ? null
        : WindowsTimeZones.FileOf(name) is { } file ? new() { Length = file.Length }
        : WindowsTimeZones.Names.Any(each => each.StartsWith(name + "/", StringComparison.Ordinal)) ? new() { IsDirectory = true }
        : null;

    protected override IEnumerable<string> GetNames(string path) =>
        path == "/" ? [OnTheWay[1..]]
        : path == OnTheWay ? [InHere[(OnTheWay.Length + 1)..]]
        : WindowsTimeZones.Names.Where(name => $"{InHere}/{name}".StartsWith(path + "/", StringComparison.Ordinal)).Select(name => $"{InHere}/{name}"[(path.Length + 1)..].Split('/')[0]);

    protected override Stream OpenFile(string path, FileAccess access) =>
        NameAt(path) is { } name && WindowsTimeZones.FileOf(name) is { } file ? new MemoryStream(file, writable: false) : throw new FileNotFoundException(null, path);
}
