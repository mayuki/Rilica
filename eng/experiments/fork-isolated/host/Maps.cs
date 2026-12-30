using Microsoft.Win32.SafeHandles;
namespace Rilica.LinuxSyscalls;

internal sealed partial class LinearProgramMemory
{
    // Each intact shared mapping keeps its backing file alive across fork.
    // Anonymous mappings use a private, unlinked temporary file.
    sealed class Region(SafeFileHandle file, long offset = 0, bool mappedFile = false)
    {
        public readonly SafeFileHandle File = file;
        public readonly long Offset = offset;
        public readonly bool IsFile = mappedFile;
        int users = 1;
        public Region Retain() { Interlocked.Increment(ref users); return this; }
        public void Release() { if (Interlocked.Decrement(ref users) == 0) File.Dispose(); }
    }

    readonly Dictionary<Overlay, Region> aliases = new();
    void ReleaseMappings()
    {
        foreach (var pair in aliases) pair.Value.Release();
        aliases.Clear();
    }

    long MapAliasFile(SafeFileHandle original, long length, long offset)
    {
        long result = HostKernel.Duplicate(original, out var file);
        if (result < 0) return result;
        long address = Cover(length, 0, ReadWrite, true, true,
            (at, size) => HostKernel.MapAt(at, file, size, ReadWrite, true, offset));
        if (address < 0) file.Dispose();
        else aliases.Add(_overlays.Single(o => o.Start == address), new Region(file, offset, true));
        return address;
    }

    long MapAlias(long length)
    {
        string path = Path.Combine(Path.GetTempPath(), Path.GetRandomFileName());
        var file = File.OpenHandle(path, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.ReadWrite | FileShare.Delete,
            FileOptions.DeleteOnClose);
        try
        {
            File.Delete(path);
            RandomAccess.SetLength(file, length);
            long address = Cover(length, 0, ReadWrite, true, false,
                (at, size) => HostKernel.MapAt(at, file, size, ReadWrite, true, 0));
            if (address < 0) return address;
            aliases.Add(_overlays.Single(o => o.Start == address), new Region(file));
            file = null!;
            return address;
        }
        finally { file?.Dispose(); }
    }

    public void CopyLayout(LinearProgramMemory parent)
    {
        if (parent._pagesStart != _pagesStart) throw new InvalidOperationException("different data layout");
        _break = parent._break;
        _pagesEnd = parent._pagesEnd;
        _free.AddRange(parent._free);
        foreach (var overlay in parent._overlays)
        {
            if (!parent.aliases.TryGetValue(overlay, out var region) ||
                overlay.Mapped.Count != 1 || overlay.Mapped[0] != (overlay.Start, overlay.End))
                throw new NotSupportedException("only intact, writable shared pages in this experiment");
            long at = _memory.Pointer + overlay.Start, length = overlay.End - overlay.Start;
            if (overlay.Start < _pagesStart || overlay.End > _memory.Size || length <= 0 ||
                HostKernel.MapAt(at, region.File, length, ReadWrite, true, region.Offset) != at)
                throw new IOException("shared mapping");
            var pages = new SystemPages(at, at + length, ReadWrite, shared: true, isFile: region.IsFile);
            var copy = new Overlay(overlay.Start, overlay.End, overlay.Mapped[0], pages);
            _overlays.Add(copy);
            aliases.Add(copy, region.Retain());
        }
    }
}
