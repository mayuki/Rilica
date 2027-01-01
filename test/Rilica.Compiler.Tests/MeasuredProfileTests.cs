using System.Reflection;
using Rilica.Compiler.Profiles;
using Rilica.TestSupport;

namespace Rilica.Compiler.Tests;

/// <summary>
/// The profile that is made of .NET's counts of a run. The assembly is this one, whose methods below stand for a program's. That .NET writes such counts
/// is a test of a process (<c>ExecutableTests.Profile</c> of the tool's tests).
/// </summary>
public class MeasuredProfileTests
{
    private static class Counted
    {
        public static int Method(int n) => n > 0 ? n : -n;

        public static int Other(int n) => n > 1 ? n : 1;

        public static int Overloaded(int n) => n > 0 ? n : -n;

        public static long Overloaded(long n) => n > 0 ? n : -n;

        public static int Overloaded(int n, int m) => n > m ? n * 1000 : m * 2000;

        public static int Twins(int n) => n == 0 ? 1 : n;

        public static uint Twins(uint n) => n == 0 ? 1 : n;

        public static T Generic<T>(T a, T b) => a is null ? b : a;
    }

    private static MethodInfo MethodOf(string name, params Type[] types) => typeof(Counted).GetMethod(name, types)!;

    /// <summary>What .NET writes of a method before its records.</summary>
    private static string Header(MethodInfo method) =>
        $"""
        @@@ codehash 0xE8170090 methodhash 0x1E216873 ilSize 0x{method.GetMethodBody()!.GetILAsByteArray()!.Length:X8} records 0x00000002
        MethodName: {method.DeclaringType!.FullName}.{method.Name}
        Signature: int32  (int32)

        """;

    private static (int Methods, byte[] Profile) Write(string counts)
    {
        using var output = new MemoryStream();
        int methods = MeasuredProfile.Write(
            File.ReadAllBytes(typeof(MeasuredProfileTests).Assembly.Location), new StringReader($"*** START PGO Data, max index = 1 ***\n{counts}*** END PGO Data ***\n"), output);
        return (methods, output.ToArray());
    }

    private static Dictionary<MethodBase, ProfileCounts.Way[]> Read(byte[] profile) => ProfileCounts.Of(typeof(MeasuredProfileTests).Assembly, profile);

    [Fact]
    public void AMethodHasTheCountsOfItsWays()
    {
        var (methods, profile) = Write(
            Header(MethodOf("Method", typeof(int))) +
            """
            Schema InstrumentationKind 385 ILOffset 4 Count 1 Other 7
            4294967295
            Schema InstrumentationKind 386 ILOffset 6 Count 1 Other 0
            7 2

            """ +
            Header(MethodOf("Other", typeof(int))) +
            """
            Schema InstrumentationKind 386 ILOffset 4294967295 Count 1 Other 5
            0 0

            """);
        Assert.Equal(2, methods);
        var ways = Read(profile);
        Assert.Equal([new(4, 7, 4294967295), new(6, 0, (2L << 32) + 7)], ways[MethodOf("Method", typeof(int))]);
        Assert.Equal([new(-1, 5, 0)], ways[MethodOf("Other", typeof(int))]);
        Assert.Equal(2, ways.Count);
    }

    /// <summary>An application may load an assembly more than once, each time with methods of their own.</summary>
    [Fact]
    public void CountsOfAnAssemblyThatIsLoadedTwiceAreAddedUp()
    {
        string Counted(int one, int other) => Header(MethodOf("Method", typeof(int))) +
            $"Schema InstrumentationKind 386 ILOffset 4 Count 1 Other 7\n{one} 0\nSchema InstrumentationKind 386 ILOffset 6 Count 1 Other 0\n{other} 0\n";
        var (methods, profile) = Write(Counted(10, 1) + Counted(20, 2) + Counted(30, 4));
        Assert.Equal(1, methods);
        Assert.Equal([new(4, 7, 60), new(6, 0, 7)], Assert.Single(Read(profile)).Value);
    }

    /// <summary>.NET counts the types of objects and the lengths of copies too, and the methods of all that the process has.</summary>
    [Fact]
    public void WhatIsNoWayOfAMethodOfTheAssemblyIsLeftOut()
    {
        var (methods, profile) = Write(
            """
            @@@ codehash 0xE8170090 methodhash 0x1E216873 ilSize 0x00000030 records 0x00000001
            MethodName: System.String.Concat
            Signature: class System.String  (class System.String,class System.String)
            Schema InstrumentationKind 386 ILOffset 1 Count 1 Other 2
            9 0

            """ +
            Header(MethodOf("Method", typeof(int))) +
            """
            Schema InstrumentationKind 130 ILOffset 65 Count 1 Other 536870912
            12 0
            Schema InstrumentationKind 195 ILOffset 65 Count 2 Other 0
            TypeHandle: System.Object, System.Private.CoreLib, Version=11.0.0.0
            TypeHandle: NULL
            Schema InstrumentationKind 386 ILOffset 4 Count 1 Other 7
            3 0

            """);
        Assert.Equal(1, methods);
        Assert.Equal([new(4, 7, 3)], Assert.Single(Read(profile)).Value);
    }

    /// <summary>Methods with one name are told apart by the size of their code, and have no counts where that is the same.</summary>
    [Fact]
    public void CountsAreNotThoseOfAnotherMethodWithTheName()
    {
        const string record = "Schema InstrumentationKind 386 ILOffset 4 Count 1 Other 7\n3 0\n";
        var (one, two, other) = (MethodOf("Overloaded", typeof(int)), MethodOf("Overloaded", typeof(long)), MethodOf("Overloaded", typeof(int), typeof(int)));
        int size = one.GetMethodBody()!.GetILAsByteArray()!.Length;
        Assert.NotEqual(size, two.GetMethodBody()!.GetILAsByteArray()!.Length);
        Assert.NotEqual(size, other.GetMethodBody()!.GetILAsByteArray()!.Length);

        var (methods, profile) = Write(Header(other) + record + Header(one) + record);
        Assert.Equal(2, methods);
        Assert.Equal([one, other], Read(profile).Keys.OrderBy(static method => method.GetParameters().Length));

        // (one that the assembly has with another size was compiled since, or is of another assembly)
        (methods, profile) = Write((Header(one) + record).Replace($"ilSize 0x{size:X8}", "ilSize 0x00000FFF", StringComparison.Ordinal));
        Assert.Equal(0, methods);
        Assert.Empty(profile);

        var (twin, same) = (MethodOf("Twins", typeof(int)), MethodOf("Twins", typeof(uint)));
        Assert.Equal(twin.GetMethodBody()!.GetILAsByteArray()!.Length, same.GetMethodBody()!.GetILAsByteArray()!.Length);
        Assert.Equal(0, Write(Header(twin) + record + Header(same) + record).Methods);

        // (a generic method is counted for some types, which the name does not say)
        Assert.Equal(0, Write(Header(typeof(Counted).GetMethod("Generic")!) + record).Methods);
    }
}
