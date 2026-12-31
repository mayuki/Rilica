namespace Rilica.LinuxSyscalls.Tests;

/// <summary>A directory of the system's for a test, which is gone after it.</summary>
internal sealed class TemporaryDirectory : IDisposable
{
    public string FullName { get; } = Directory.CreateTempSubdirectory("rilica-files-").FullName;

    public void Dispose() => Directory.Delete(FullName, recursive: true);
}
