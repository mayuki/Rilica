namespace Rilica.TestSupport;

/// <summary>What the tests need besides .NET: clang, and the C libraries that the scripts of <c>eng</c> build.</summary>
public static class Toolchain
{
    /// <summary>
    /// Whether a test fails where clang or the sysroot of musl is not there, which it is skipped for otherwise
    /// (<c>RILICA_TESTS_REQUIRE_TOOLCHAIN=1</c>). On a machine that is to run these tests, all could be skipped without anybody noticing.
    /// </summary>
    public static bool IsRequired => Environment.GetEnvironmentVariable("RILICA_TESTS_REQUIRE_TOOLCHAIN") == "1";
}
