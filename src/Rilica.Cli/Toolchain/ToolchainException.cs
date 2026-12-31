namespace Rilica.Cli.Toolchain;

/// <summary>What keeps a command of the toolchain from its work, as it is told to the user.</summary>
internal sealed class ToolchainException(string message) : Exception(message);
