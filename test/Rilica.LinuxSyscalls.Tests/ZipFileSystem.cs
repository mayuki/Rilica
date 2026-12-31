using System.IO.Compression;

namespace Rilica.LinuxSyscalls.Tests;

/// <summary>The files in a ZIP archive. It is the example of <c>docs/usage.md</c>, "Custom file systems".</summary>
internal sealed class ZipFileSystem : CustomFileSystem
{
    private readonly string _path;
    private readonly Dictionary<string, ProgramFileInfo> _infos = [];
    private readonly ILookup<string, string> _names;

    public ZipFileSystem(string path)
    {
        _path = path;
        using var archive = ZipFile.OpenRead(path);
        foreach (var entry in archive.Entries)
        {
            string name = "/" + entry.FullName.TrimEnd('/');
            bool isDirectory = entry.FullName.EndsWith('/');
            var time = entry.LastWriteTime;
            _infos[name] = new() { IsDirectory = isDirectory, Length = entry.Length, LastWriteTime = time };

            // Many archives do not list their directories.
            while ((name = name[..name.LastIndexOf('/')]) != "")
            {
                _infos.TryAdd(name, new() { IsDirectory = true, LastWriteTime = time });
            }
        }

        _names = _infos.Keys.ToLookup(
            name => name[..Math.Max(name.LastIndexOf('/'), 1)], name => name[(name.LastIndexOf('/') + 1)..]);
    }

    protected override ProgramFileInfo? GetInfo(string path) => _infos.TryGetValue(path, out var info) ? info : null;

    protected override IEnumerable<string> GetNames(string path) => _names[path];

    protected override Stream OpenFile(string path, FileAccess access)
    {
        // Threads cannot share a ZipArchive, so each file opens its own. The copy in memory can seek.
        using var archive = ZipFile.OpenRead(_path);
        using var entry = archive.GetEntry(path[1..])!.Open();
        var contents = new MemoryStream();
        entry.CopyTo(contents);
        contents.Position = 0;
        return contents;
    }
}
