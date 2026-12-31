using Microsoft.Win32.SafeHandles;
namespace Rilica.LinuxSyscalls;

internal sealed partial class LinearProgramMemory
{
    internal sealed class Region(SafeFileHandle file, long offset = 0, bool mappedFile = false)
    {
        public readonly SafeFileHandle File = file;
        public readonly long Offset = offset;
        public readonly bool IsFile = mappedFile;
        int users = 1;
        public Region Retain() { Interlocked.Increment(ref users); return this; }
        public void Release() { if (Interlocked.Decrement(ref users) == 0) File.Dispose(); }
    }

    sealed record Alias(Region Region, int Protection)
    {
        public void Release() => Region.Release();
    }

    readonly Dictionary<Overlay, Alias> aliases = new();
    void ReleaseMappings()
    {
        foreach (var alias in aliases.Values) alias.Release();
        aliases.Clear();
    }

    internal static Region NewRegion(long length)
    {
        string path = Path.Combine(Path.GetTempPath(), Path.GetRandomFileName());
        var file = File.OpenHandle(path, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.ReadWrite | FileShare.Delete,
            FileOptions.DeleteOnClose);
        try
        {
            File.Delete(path);
            RandomAccess.SetLength(file, length);
            return new Region(file);
        }
        catch { file.Dispose(); throw; }
    }

    internal long MapRegion(Region region, long length, int protection)
    {
        if (!TakesSystemPages || Environment.SystemPageSize != PageSize) return -(long)LinuxErrno.NotSupported;
        long address = Cover(length, 0, protection, true, region.IsFile,
            (at, size) => HostKernel.MapAt(at, region.File, size, protection, true, region.Offset));
        if (address >= 0)
            aliases.Add(_overlays.Single(o => o.Start == address), new Alias(region.Retain(), protection));
        return address;
    }

    long MapAliasFile(SafeFileHandle original, long length, long offset, int protection)
    {
        long result = HostKernel.Duplicate(original, out var file);
        if (result < 0) return result;
        var region = new Region(file, offset, true);
        try { return MapRegion(region, length, protection); }
        finally { region.Release(); }
    }

    long MapAlias(long length, int protection)
    {
        var region = NewRegion(length);
        try { return MapRegion(region, length, protection); }
        finally { region.Release(); }
    }

    public void CopyLayout(LinearProgramMemory parent)
    {
        if (parent._pagesStart != _pagesStart) throw new InvalidOperationException("different data layout");
        _break = parent._break;
        _pagesEnd = parent._pagesEnd;
        _free.AddRange(parent._free);
        foreach (var overlay in parent._overlays)
        {
            if (overlay.Pages is { IsShared: false } && Environment.SystemPageSize == PageSize)
            {
                // The snapshot already holds the private bytes, including
                // dirty pages. Reopening the file would lose those changes.
                long first = _memory.Pointer + overlay.Start, end = _memory.Pointer + overlay.End;
                var privatePages = new SystemPages(first, end, ReadWrite, shared: false, isFile: false);
                var snapshot = new Overlay(overlay.Start, overlay.End, (0, 0), privatePages);
                snapshot.Mapped.AddRange(overlay.Mapped);
                _overlays.Add(snapshot);
                foreach (var (from, to) in overlay.Mapped)
                {
                    for (long page = from; page < to; page += PageSize)
                    {
                        if (parent.CountAccessible(page, 1, writes: true, mayBeNone: true) != 0) continue;
                        if (privatePages.Protect(_memory.Pointer + page, _memory.Pointer + page + PageSize, 1) < 0)
                            throw new IOException("private mapping protection");
                        SetProtection(page, page + PageSize, 1);
                    }
                }
                continue;
            }
            if (!parent.aliases.TryGetValue(overlay, out var alias))
                throw new NotSupportedException("unknown mapping at fork");
            var region = alias.Region;
            long at = _memory.Pointer + overlay.Start, length = overlay.End - overlay.Start;
            if (overlay.Start < _pagesStart || overlay.End > _memory.Size || length <= 0 ||
                HostKernel.MapAt(at, region.File, length, alias.Protection, true, region.Offset) != at)
                throw new IOException("shared mapping");
            var pages = new SystemPages(at, at + length, alias.Protection, shared: true, isFile: region.IsFile);
            var copy = new Overlay(overlay.Start, overlay.End, (0, 0), pages);
            copy.Mapped.AddRange(overlay.Mapped);
            _overlays.Add(copy);
            aliases.Add(copy, new Alias(region.Retain(), alias.Protection));
            SetProtection(overlay.Start, overlay.End, alias.Protection);
        }
    }
}
