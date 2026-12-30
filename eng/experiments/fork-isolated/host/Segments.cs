namespace Rilica.LinuxSyscalls;

internal sealed partial class OwnSegments
{
    // Aliases share the bytes. Key and attachment metadata are a snapshot,
    // so this covers lookup of segments created before fork only.
    public void ImportExisting(OwnSegments parent)
    {
        _next = parent._next;
        foreach (var (id, original) in parent._segments)
        {
            var copy = new Segment(original.Address, original.Status);
            foreach (var attachment in original.Attached) copy.Attached.Add([.. attachment]);
            _segments.Add(id, copy);
        }
    }
}
