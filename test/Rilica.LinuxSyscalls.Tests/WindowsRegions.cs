using System.Runtime.InteropServices;

namespace Rilica.LinuxSyscalls.Tests;

/// <summary>What files the process has mapped, as Windows tells it (<c>/proc/self/maps</c> is Linux's).</summary>
internal static class WindowsRegions
{
    [StructLayout(LayoutKind.Sequential)]
    private struct Region
    {
        public nint Base, AllocationBase;
        public uint AllocationProtection;
        public nint Size;
        public uint State, Protection, Kind;
    }

    /// <summary>The paths of the files on their volumes, one for each mapping.</summary>
    public static List<string> Files()
    {
        const uint Mapped = 0x40000;
        var files = new List<string>();
        char[] name = new char[1024];
        for (nint address = 0; VirtualQuery(address, out var region, Marshal.SizeOf<Region>()) != 0; address = region.Base + region.Size)
        {
            // (a mapping whose pages are not all for the same is several regions)
            if (region.Kind == Mapped && region.Base == region.AllocationBase)
            {
                int length = K32GetMappedFileNameW(-1, region.Base, name, name.Length);
                files.Add(new string(name, 0, length));
            }
        }

        return files;
    }

    [DllImport("kernel32")]
    private static extern nint VirtualQuery(nint address, out Region region, nint size);

    [DllImport("kernel32", CharSet = CharSet.Unicode)]
    private static extern int K32GetMappedFileNameW(nint process, nint address, [Out] char[] name, int size);
}
