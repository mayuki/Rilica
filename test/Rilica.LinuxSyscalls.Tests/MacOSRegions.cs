using System.Runtime.InteropServices;
using System.Text;

namespace Rilica.LinuxSyscalls.Tests;

/// <summary>What files the process has mapped, as macOS tells it (<c>/proc/self/maps</c> is Linux's).</summary>
internal static class MacOSRegions
{
    // struct proc_regionwithpathinfo
    private const int RegionPathInfo = 8, Size = 1272, Address = 80, Length = 88, FilePath = 248;

    /// <summary>The paths of the files, one for each region of memory that is a file's.</summary>
    public static List<string> Files()
    {
        var files = new List<string>();
        byte[] info = new byte[Size];
        for (ulong address = 0; proc_pidinfo(Environment.ProcessId, RegionPathInfo, address, info, Size) == Size;)
        {
            var path = info.AsSpan(FilePath);
            path = path[..path.IndexOf((byte)0)];
            if (path.Length > 0)
            {
                files.Add(Encoding.UTF8.GetString(path));
            }

            address = BitConverter.ToUInt64(info, Address) + BitConverter.ToUInt64(info, Length);
        }

        return files;
    }

    [DllImport("libc")]
    private static extern int proc_pidinfo(int process, int flavor, ulong argument, [Out] byte[] buffer, int size);
}
