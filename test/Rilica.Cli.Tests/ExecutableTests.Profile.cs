using System.Reflection;
using System.Reflection.Emit;

namespace Rilica.Cli.Tests;

// The profile of an earlier run (.mibc), which Native AOT compiles a program by
public sealed partial class ExecutableTests
{
    /// <summary>Writes a profile without counts. Its format is an assembly, in which a method lists the groups of counted methods.</summary>
    private void WriteProfile(string file, string name)
    {
        var assembly = new PersistedAssemblyBuilder(new AssemblyName(name), typeof(object).Assembly);
        var module = assembly.DefineDynamicModule(name);
        module.DefineGlobalMethod("AssemblyDictionary", MethodAttributes.Public | MethodAttributes.Static, typeof(void), []).GetILGenerator().Emit(OpCodes.Ret);
        module.CreateGlobalFunctions();
        assembly.Save(At(file));
    }

    [Fact]
    public void IsPublishedWithItsProfiles()
    {
        Assert.Equal(0, Compile(Library.Musl, "int main(int argc, char **argv) { return argc; }", "--executable"));
        WriteProfile("one.mibc", "one");
        WriteProfile("two.mibc", "two");

        // (the path is one from where the command is given)
        PublishProgram(AheadOfTime, "-p:RilicaProfile=*.mibc");
        string options = Assert.Single(Directory.GetFiles(At("artifacts"), "*.ilc.rsp", SearchOption.AllDirectories));
        Assert.Equal(["--mibc:" + At("one.mibc"), "--mibc:" + At("two.mibc")], File.ReadAllLines(options).Where(static line => line.StartsWith("--mibc:", StringComparison.Ordinal)).Order());
        Assert.Equal((3, "", ""), Start(At("out/" + NameOf("program")), "", "3", "4"));

        // It is compiled again where a profile is another, be its file the older one, and not where they are the same
        string machineCode = Assert.Single(Directory.GetFiles(At("artifacts"), "program.o*", SearchOption.AllDirectories));
        var compiled = File.GetLastWriteTimeUtc(machineCode);
        PublishProgram(AheadOfTime, "-p:RilicaProfile=*.mibc");
        Assert.Equal(compiled, File.GetLastWriteTimeUtc(machineCode));

        WriteProfile("two.mibc", "three");
        File.SetLastWriteTimeUtc(At("two.mibc"), compiled.AddHours(-1));
        PublishProgram(AheadOfTime, "-p:RilicaProfile=*.mibc");
        Assert.NotEqual(compiled, File.GetLastWriteTimeUtc(machineCode));

        foreach (string none in new[] { "three.mibc", "*.txt" })
        {
            var (exitCode, output, error) = Publish("program.dll", AheadOfTime, $"-p:RilicaProfile={none}");
            Assert.NotEqual(0, exitCode);
            Assert.Contains($"There is no profile {none}", output + error);
        }
    }
}
