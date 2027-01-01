namespace Rilica.Runtime;

/// <summary>Tells whether Rilica.LinuxSyscalls, which uses what is internal here, is of the same build as this library.</summary>
/// <remarks>
/// As packages the two can come to an application in different versions, since NuGet takes the newest version of each that
/// something asks for. Without this check, such a pair fails at some later call, by a method that is not there. The check has to
/// stay as it is: the libraries that call it are older or newer than this one.
/// </remarks>
internal static partial class RuntimeBuild
{
    /// <summary>Throws if the library that calls this was compiled with another version of this one.</summary>
    /// <param name="version">What <c>Version</c> was then. It is a constant, which the compiler copies into the library.</param>
    public static void Check(string version)
    {
        if (version != Version)
        {
            throw new InvalidOperationException(
                $"Rilica.LinuxSyscalls is of the version {version}, and Rilica.Runtime of the version {Version}. " +
                "Refer to the same version of both packages.");
        }
    }
}
