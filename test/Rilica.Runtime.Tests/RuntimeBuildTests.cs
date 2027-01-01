namespace Rilica.Runtime.Tests;

public class RuntimeBuildTests
{
    [Fact]
    public void TellsALibraryOfAnotherVersionWhatIsWrong()
    {
        var error = Assert.Throws<InvalidOperationException>(() => RuntimeBuild.Check("0.0.1-other"));
        Assert.Contains("Rilica.LinuxSyscalls is of the version 0.0.1-other, and Rilica.Runtime of the version " + RuntimeBuild.Version, error.Message);
    }

    [Fact]
    public void AcceptsALibraryOfTheSameVersion() => RuntimeBuild.Check(RuntimeBuild.Version);
}
