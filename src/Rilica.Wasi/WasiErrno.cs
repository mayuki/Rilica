namespace Rilica.Wasi;

/// <summary>What a function of WASI answers: 0, or what went wrong, by the numbers of <c>wasi_snapshot_preview1</c>.</summary>
public enum WasiErrno
{
    Success = 0,
    TooBig = 1,
    Access = 2,
    Again = 6,
    BadDescriptor = 8,
    Busy = 10,
    Exists = 20,
    Fault = 21,
    FileTooBig = 22,
    Invalid = 28,
    IO = 29,
    IsDirectory = 31,
    NameTooLong = 37,
    NoEntry = 44,
    NoMemory = 48,
    NoSpace = 51,
    NotImplemented = 52,
    NotDirectory = 54,
    NotEmpty = 55,
    NotSupported = 58,
    NotPermitted = 63,
    BrokenPipe = 64,
    ReadOnly = 69,
    NotSeekable = 70,
    OtherDevice = 75,
    NotCapable = 76,
}

/// <summary>The program ended itself (<c>proc_exit</c>, which C's <c>exit</c> ends in) with a code.</summary>
public sealed class WasiExitException(int exitCode) : Exception($"The program exited with {exitCode}")
{
    public int ExitCode { get; } = exitCode;
}
