using System.Buffers.Binary;
using System.Diagnostics;
using System.Reflection;
using System.Reflection.Emit;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using System.Runtime.Loader;
using System.Text;
using Rilica.Compiler.Merging;
using Rilica.Linker;
using Rilica.Runtime;
using Rilica.TestSupport;

namespace Rilica.Compiler.Tests;

/// <summary>
/// Programs whose assembly has in itself what it uses of the runtime and of its host (<see cref="CompilerOptions.StaticLink"/>).
/// The hosts of these tests are compiled for them and are nowhere to be found: what still referred to one would fail.
/// </summary>
public sealed class StaticLinkTests
{
    private static readonly ReferenceAssembly s_runtime = Read(typeof(LinearMemory).Assembly.Location);

    private static ReferenceAssembly Read(string path) => ReferenceAssembly.Read(File.ReadAllBytes(path), Path.GetFileName(path));

    private static ReferenceAssembly Host(string source, string name = "Test.Host", params byte[][] references) =>
        ReferenceAssembly.Read(CSharp.CompileLibrary(name, source, references), name + ".dll");

    private static CompiledProgram Build(string source, ReferenceAssembly? host = null, Action<CompilerOptions>? compile = null, string[]? clangOptions = null, AddressModel model = AddressModel.Host) =>
        CompiledProgram.Build(source, new CompiledProgram.Options
        {
            ClangOptions = clangOptions ?? ["-O1"],
            Triple = Clang.TripleAArch64,
            Link = options => options.AddressModel = model,
            Compile = options =>
            {
                options.StaticLink = true;
                options.References.Add(s_runtime);
                if (host is not null)
                {
                    options.References.Add(host);
                    options.ImportBindings["env"] = new ImportBinding(host.Name, "Test.Host.Imports");
                }

                compile?.Invoke(options);
            },
            Initialize = false,
        });

    private static string[] ReferencesOf(byte[] image) => Look(image, static metadata =>
        metadata.AssemblyReferences.Select(handle => metadata.GetString(metadata.GetAssemblyReference(handle).Name)).Order().ToArray());

    private static T Look<T>(byte[] image, Func<MetadataReader, T> look)
    {
        using var file = new PEReader([.. image]);
        return look(file.GetMetadataReader());
    }

    private static string[] PublicTypesOf(CompiledProgram program) => [.. program.Assembly.GetExportedTypes().Select(static type => type.FullName!).Order()];

    private const string Sorting =
        """
        void sort(int *values, long count, int (*compare)(const void *, const void *))
        {
            for (long i = 1; i < count; i++)
                for (long j = i; j > 0 && compare(&values[j - 1], &values[j]) > 0; j--)
                {
                    int value = values[j];
                    values[j] = values[j - 1];
                    values[j - 1] = value;
                }
        }
        int falling(const void *a, const void *b) { return *(const int *)b - *(const int *)a; }
        __int128 product;
        long high(long a, long b) { product = (__int128)a * b / 3; return product >> 64; }
        """;

    private const string SortingUser =
        """
        using Rilica.Test.Program;
        public static class User
        {
            static unsafe int Compare(void* a, void* b) => (*(int*)a).CompareTo(*(int*)b);
            static readonly unsafe void* s_compare = Callbacks.Create(&Compare);
            public static unsafe string Sorted(bool rising)
            {
                int* values = stackalloc int[] { 5, -3, 9, 0 };
                Exports.sort(values, 4, rising ? s_compare : FunctionPointers.falling());
                return $"{values[0]} {values[1]} {values[2]} {values[3]} {Exports.high(1L << 62, 12)}";
            }
        }
        """;

    [Fact]
    public void AProgramRefersToNothingButTheFrameworkAndShowsWhatItExports()
    {
        using var program = Build(Sorting);

        Assert.All(ReferencesOf(program.Image), static name => Assert.StartsWith("System.", name));
        Assert.Equal(["Rilica.Test.Program.Callbacks", "Rilica.Test.Program.Exports", "Rilica.Test.Program.FunctionPointers"], PublicTypesOf(program));

        // Whoever calls it needs nothing else either
        var sorted = program.LoadUser(SortingUser).GetType("User")!.GetMethod("Sorted")!;
        Assert.Equal("-3 0 5 9 1", sorted.Invoke(null, [true]));
        Assert.Equal("9 5 0 -3 1", sorted.Invoke(null, [false]));
    }

    [Fact]
    public void WithoutTheOptionTheAssemblyIsAsItWas()
    {
        using var program = Build(Sorting, compile: static options => options.StaticLink = false);

        Assert.Contains("Rilica.Runtime", ReferencesOf(program.Image));
        Assert.Contains("Rilica.Test.Program.Module", PublicTypesOf(program));
    }

    [Fact]
    public void OnlyWhatIsUsedIsThere()
    {
        using var program = Build("int next(int v) { return v + 1; }");
        using var other = Build(Sorting);

        Assert.Equal(6, program.Call<int>("next", 5));
        var names = program.Assembly.GetTypes().Select(static type => type.Name).ToList();
        Assert.Contains("FunctionTable", names);
        Assert.DoesNotContain("LinearMemory", names);
        Assert.DoesNotContain("SoftFloat", names);
        int MethodsOf(CompiledProgram of) => of.Assembly.GetType("Rilica.Runtime.Ops")!.GetMethods(BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic).Length;
        Assert.InRange(MethodsOf(program), 1, MethodsOf(other) - 1);
        Assert.InRange(MethodsOf(other), 2, 20);
    }

    [Fact]
    public void TheSameProgramIsTheSameFile()
    {
        using CompiledProgram first = Build(Sorting), second = Build(Sorting);
        Assert.Equal(first.Image, second.Image);
    }

    [Fact]
    public void TellsWhichVersionsItHasInIt()
    {
        using var program = Build(Sorting);
        string version = typeof(LinearMemory).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()!.InformationalVersion;
        Assert.Equal(version, program.Assembly.GetCustomAttributes<AssemblyMetadataAttribute>().Single(static data => data.Key == "Rilica.Runtime").Value);
    }

    // ---- What a host may be made of ----

    /// <summary>A host with what the C# compiler makes of its language: each case is a text.</summary>
    private const string Language =
        """
        using System;
        using System.Collections;
        using System.Collections.Generic;
        using System.Diagnostics;
        using System.Reflection;
        using System.Runtime.CompilerServices;
        using System.Runtime.InteropServices;
        using System.Text;
        using System.Threading;
        using System.Threading.Tasks;

        namespace Test.Host
        {
            public static unsafe class Imports
            {
                public static long describe(long which, long to, long size) => Encoding.UTF8.GetBytes(Describe(which), new Span<byte>((void*)to, (int)size));

                private static string Describe(long which) => which switch
                {
                    0 => Generics.Describe(),
                    1 => Interfaces.Describe(),
                    2 => string.Join(",", Iterators.Squares(4)),
                    3 => Asynchronous.DescribeAsync().GetAwaiter().GetResult(),
                    4 => Exceptions.Describe(),
                    5 => "" + Texts.NumberOf("seven") + Texts.NumberOf("two") + Texts.NumberOf("none"),
                    6 => Layouts.Describe(),
                    7 => new Point(3, 4) { Name = "p" } + " " + Color.Green + " " + (Color.Red | Color.Blue),
                    8 => Delegates.Describe(),
                    9 => Attributes.Describe(),
                    10 => Threads.Describe(),
                    11 => Arrays.Describe(),
                    _ => throw new ArgumentOutOfRangeException(nameof(which)),
                };
            }

            internal static class Generics
            {
                private abstract class Shape<T> where T : struct
                {
                    protected static int s_made;
                    public T Value;
                    protected Shape() => s_made++;
                    public virtual string Say<U>(U other) where U : IFormattable => $"{Value}/{other.ToString("X", null)}/{typeof(U).Name}/{s_made}";
                    public static int Made => s_made;
                }
                private sealed class Square<T> : Shape<T> where T : unmanaged
                {
                    public override unsafe string Say<U>(U other) => base.Say(other) + "/" + sizeof(T);
                }
                private sealed class Made { public int Number = 42; }
                private static T Make<T>() where T : class, new() => new T();
                private static unsafe int SizeOf<T>() where T : unmanaged => sizeof(T);
                private struct Pair<A, B> { public A First; public B Second; }
                public static string Describe()
                {
                    var square = new Square<long> { Value = 7 };
                    var numbers = new Dictionary<string, List<Pair<int, byte>>> { ["x"] = [new() { First = 1, Second = 2 }] };
                    return $"{square.Say(255)} {Shape<long>.Made} {Shape<int>.Made} {Make<Made>().Number} {SizeOf<Pair<int, byte>>()} {numbers["x"][0].Second}";
                }
            }

            internal interface ISpeaker
            {
                string Name { get; }
                string Speak() => Name + "?";
                static abstract int Legs { get; }
            }
            internal sealed class Dog : ISpeaker, IComparable<Dog>, IDisposable
            {
                string ISpeaker.Name => "dog";
                public static int Legs => 4;
                public int CompareTo(Dog? other) => other is null ? 1 : 0;
                public static int Disposed;
                public void Dispose() => Disposed++;
            }
            internal sealed class Bird : ISpeaker
            {
                public string Name => "bird";
                public string Speak() => "tweet";
                static int ISpeaker.Legs => 2;
            }
            internal static class Interfaces
            {
                private static string Of<T>(T speaker) where T : ISpeaker => speaker.Speak() + T.Legs;
                public static string Describe()
                {
                    using (var dog = new Dog())
                    {
                        return Of(dog) + Of(new Bird()) + Comparer<Dog>.Default.Compare(dog, null) + Dog.Disposed;
                    }
                }
            }

            internal static class Iterators
            {
                public static IEnumerable<int> Squares(int count)
                {
                    try
                    {
                        for (int i = 0; i < count; i++) yield return i * i;
                    }
                    finally
                    {
                        count = 0;
                    }
                }
            }

            internal static class Asynchronous
            {
                private static async ValueTask<int> LaterAsync(int value)
                {
                    await Task.Yield();
                    return value + 1;
                }
                public static async Task<string> DescribeAsync()
                {
                    int sum = 0;
                    for (int i = 0; i < 3; i++) sum += await LaterAsync(i).ConfigureAwait(false);
                    return "sum " + sum;
                }
            }

            internal static class Exceptions
            {
                private sealed class OwnException(int code) : Exception("own " + code) { public int Code => code; }
                public static string Describe()
                {
                    string log = "";
                    foreach (int code in (int[])[1, 2, 3])
                    {
                        try
                        {
                            try { if (code == 3) throw new InvalidOperationException("other"); throw new OwnException(code); }
                            catch (OwnException e) when (e.Code == 2) { log += "filtered "; }
                            finally { log += "finally "; }
                        }
                        catch (OwnException e) { log += e.Message + " "; }
                        catch (Exception e) { log += e.GetType().Name; }
                    }
                    return log;
                }
            }

            internal static class Texts
            {
                public static int NumberOf(string text) => text switch
                {
                    "one" => 1, "two" => 2, "three" => 3, "four" => 4, "five" => 5, "six" => 6, "seven" => 70, "eight" => 8, _ => 100,
                };
            }

            internal static unsafe class Layouts
            {
                [StructLayout(LayoutKind.Explicit, Size = 24)]
                private struct Union { [FieldOffset(0)] public long Whole; [FieldOffset(4)] public int High; [FieldOffset(16)] public fixed byte Name[8]; }
                [StructLayout(LayoutKind.Sequential, Pack = 1)]
                private struct Packed { public byte A; public long B; }
                [InlineArray(5)]
                private struct Five { private int _first; }
                private static ReadOnlySpan<int> Primes => [2, 3, 5, 7, 11, 13];
                private static ReadOnlySpan<byte> Bytes => "bytes"u8;
                private static readonly double[] s_halves = [0.5, 1.5, 2.5, 3.5];
                public static string Describe()
                {
                    var union = new Union { High = 1 };
                    union.Name[3] = 9;
                    var five = new Five();
                    five[4] = 6;
                    Span<int> all = five;
                    byte* room = stackalloc byte[64];
                    int zeros = 0;
                    for (int i = 0; i < 64; i++) zeros += room[i];
                    return $"{union.Whole >> 32} {union.Name[3]} {sizeof(Union)} {sizeof(Packed)} {Marshal.SizeOf<Packed>()} {all[4]} {all.Length} {Primes[5]} {Encoding.UTF8.GetString(Bytes)} {s_halves[3]:0} {zeros}";
                }
            }

            internal record Point(int X, int Y) { public string? Name { get; init; } }
            [Flags] internal enum Color : byte { None, Red, Green, Blue = 4 }

            internal static unsafe class Delegates
            {
                private delegate int Folding(int sum, ref int value);
                private delegate int OfC(int value);
                [UnmanagedCallersOnly] private static int Thrice(int value) => value * 3;
                private static event Action<string>? Said;
                private static int Twice(int value) => value * 2;
                public static string Describe()
                {
                    string heard = "";
                    Action<string> hear = text => heard += text;
                    Said += hear;
                    Said("a");
                    Said -= hear;
                    Said?.Invoke("b");
                    Folding fold = (int sum, ref int value) => sum + value++;
                    int two = 2;
                    delegate*<int, int> twice = &Twice;
                    Func<int, int> group = Twice;
                    return $"{heard}{fold(3, ref two)}{two}{twice(8)}{group(9)}{Marshal.GetDelegateForFunctionPointer<OfC>((nint)(delegate* unmanaged<int, int>)&Thrice)(9)}";
                }
            }

            [AttributeUsage(AttributeTargets.All)]
            internal class NamedAttribute : Attribute { public string? Name { get; set; } }
            internal sealed class LevelAttribute(int level, Type about) : NamedAttribute
            {
                public int Extra;
                public override string ToString() => $"{level} {about.Name} {Name} {Extra}";
            }
            [Level(3, typeof(Point), Name = "marked", Extra = 5)]
            internal static class Attributes
            {
                public static string Describe() => typeof(Attributes).GetCustomAttribute<LevelAttribute>()!.ToString()!;
            }

            internal static class Threads
            {
                [ThreadStatic] private static int t_count;
                private static volatile int s_seen;
                private static readonly Lock s_lock = new();
                public static string Describe()
                {
                    t_count = 5;
                    var thread = new Thread(static () => { lock (s_lock) { s_seen = ++t_count; } });
                    thread.Start();
                    thread.Join();
                    return $"{t_count} {s_seen}";
                }
            }

            internal static class Arrays
            {
                private static int Sum(in Guid id, params ReadOnlySpan<int> values) { int sum = id.ToByteArray()[0]; foreach (int v in values) sum += v; return sum; }
                public static string Describe()
                {
                    int[,] table = { { 1, 2, 3 }, { 4, 5, 6 } };
                    string[][] jagged = [["a"], ["b", "c"]];
                    table[1, 2]++;
                    (int Count, string Last) pair = (table.Length, jagged[1][^1]);
                    object boxed = pair;
                    return $"{table[1, 2]} {pair.Last} {((int, string))boxed} {Sum(new Guid(7, 0, 0, new byte[8]), 1, 2, 3)} {Math.Round(1.25m, 1)}";
                }
            }
        }
        """;

    public static TheoryData<long, string> LanguageCases => new()
    {
        { 0, "7/FF/Int32/1/8 1 0 42 8 2" },
        { 1, "dog?4tweet210" },
        { 2, "0,1,4,9" },
        { 3, "sum 6" },
        { 4, "finally own 1 filtered finally finally InvalidOperationException" },
        { 5, "702100" },
        { 6, "1 9 24 9 9 6 5 13 bytes 4 0" },
        { 7, "Point { X = 3, Y = 4, Name = p } Green Red, Blue" },
        { 8, "a53161827" },
        { 9, "3 Point marked 5" },
        { 10, "5 1" },
        { 11, "7 c (6, c) 13 1.2" },
    };

    private const string Describing =
        """
        long describe(long which, char *to, long size);
        long text(long which, char *to, long size) { return describe(which, to, size); }
        """;

    private static readonly Lazy<CompiledProgram> s_described = new(static () => Build(Describing, Host(Language)));

    [Theory]
    [MemberData(nameof(LanguageCases))]
    public void CodeOfAHostRunsInTheProgramsAssembly(long which, string expected) => Assert.Equal(expected, TextOf(s_described.Value, which));

    private static unsafe string TextOf(CompiledProgram program, long which)
    {
        byte[] text = new byte[1000];
        fixed (byte* p = text)
        {
            long length = program.Call<long>("text", which, (nint)p, (long)text.Length);
            return Encoding.UTF8.GetString(text.AsSpan(0, (int)length));
        }
    }

    [Fact]
    public void NothingOfAHostIsSeen()
    {
        Assert.Equal(["Rilica.Test.Program.Exports"], PublicTypesOf(s_described.Value));
        Assert.DoesNotContain("Test.Host", ReferencesOf(s_described.Value.Image));
    }

    [Fact]
    public void AssembliesMayReferToEachOther()
    {
        byte[] lower = CSharp.CompileLibrary("Test.Lower", """
            namespace Test.Lower
            {
                public class Base<T> { public static T? Shared; protected int _count; public int Count() => ++_count; public class Inner { public T? Value; } }
                public static class Unused { public static void Nothing() { } }
            }
            """);
        var host = Host("""
            using Test.Lower;
            namespace Test.Host
            {
                public static class Imports
                {
                    private sealed class Derived : Base<string> { public int Twice() => (_count += 2) + Count(); }
                    public static long describe(long which, long to, long size)
                    {
                        Derived.Shared = "abc";
                        return new Derived().Twice() * 100 + Base<string>.Shared.Length * 10 + new Base<int>.Inner { Value = 6 }.Value;
                    }
                }
            }
            """, "Test.Host", lower);

        using var program = Build(Describing, host, options => options.References.Add(ReferenceAssembly.Read(lower, "lower.dll")));
        Assert.Equal(536, program.Call<long>("text", 0L, (nint)0, 0L));
        Assert.DoesNotContain("Unused", program.Assembly.GetTypes().Select(static type => type.Name));
    }

    // ---- What stays public ----

    private const string Settings =
        """
        using System;
        using System.Runtime.InteropServices;
        namespace Test.Host
        {
            public delegate string Naming(Kind kind);
            public enum Kind { Plain, Special }
            public class SettingsBase { public int Offset { get; set; } }
            /// <summary>What the caller sets.</summary>
            public sealed class Settings : SettingsBase
            {
                public static Settings Default { get; set; } = new();
                public Naming? Name { get; set; }
                public event Action? Asked;
                public long Factor = 1;
                internal string Ask() { Asked?.Invoke(); return Name?.Invoke(Kind.Special) ?? "nobody"; }
                public static Settings With(long factor = 5, int offset = 1) => new() { Factor = factor, Offset = offset };
                public sealed class Nested { }
                private void Unused() { }
            }
            public sealed class Hidden { }
            public static class Imports
            {
                public static long describe(long which, long to, long size) => Settings.Default.Ask().Length * Settings.Default.Factor + Settings.Default.Offset;
            }
        }
        """;

    [Fact]
    public void ATypeThatIsToStayPublicIsUsedAsBefore()
    {
        using var program = Build(Describing, Host(Settings), static options => options.PublicTypes.Add("Test.Host.Settings"));

        Assert.Equal(
            ["Rilica.Test.Program.Exports", "Test.Host.Kind", "Test.Host.Naming", "Test.Host.Settings", "Test.Host.Settings+Nested", "Test.Host.SettingsBase"],
            PublicTypesOf(program));
        Assert.Null(program.Assembly.GetType("Test.Host.Settings")!.GetMethod("Unused", BindingFlags.Instance | BindingFlags.NonPublic));

        // (by the C# compiler: the properties, the event, the arguments that may be left out)
        var user = program.LoadUser(
            """
            using Test.Host;
            public static class User
            {
                public static unsafe string Run()
                {
                    int asked = 0;
                    Settings.Default = Settings.With(offset: 3);
                    Settings.Default.Name = static kind => kind.ToString();
                    Settings.Default.Asked += () => asked++;
                    long result = Rilica.Test.Program.Exports.text(0, null, 0);
                    return $"{result} {asked}";
                }
            }
            """);
        Assert.Equal("38 1", user.GetType("User")!.GetMethod("Run")!.Invoke(null, null));
    }

    [Theory]
    [InlineData("Test.Host.None")]
    [InlineData("None")]
    public void TellsATypeToStayPublicThatIsNotThere(string name)
    {
        var error = Assert.Throws<CompileException>(() => Build(Describing, Host(Settings), options => options.PublicTypes.Add(name)));
        Assert.Contains($"public type {name}", error.Message);
        Assert.Contains("Test.Host.dll", error.Message);
    }

    [Fact]
    public void ProgramsBesideEachOtherHaveEachTheirOwn()
    {
        // Two libraries with a runtime and a host each, and the runtime's own assembly for whoever uses that
        static CompiledProgram Named(string name) => Build(
            $"long describe(long which, char *to, long size); long {name}(void) {{ return describe(0, 0, 0); }}",
            Host("namespace Test.Host { public static class Imports { private static long s_calls; public static long describe(long which, long to, long size) => ++s_calls; } }"),
            options => options.AssemblyName = name);

        byte[] Image(string name)
        {
            using var program = Named(name);
            return program.Image;
        }

        var context = new AssemblyLoadContext("both", isCollectible: true);
        byte[] first = Image("First"), second = Image("Second");
        context.LoadFromStream(new MemoryStream(first));
        context.LoadFromStream(new MemoryStream(second));
        var user = context.LoadFromStream(new MemoryStream(CSharp.CompileLibrary(
            "User",
            """
            public static class User
            {
                public static string Run() =>
                    $"{First.Exports.First()} {First.Exports.First()} {Second.Exports.Second()} {new Rilica.Runtime.TrapException("own").Message}";
            }
            """,
            first, second, File.ReadAllBytes(typeof(TrapException).Assembly.Location))));
        Assert.Equal("1 2 1 own", user.GetType("User")!.GetMethod("Run")!.Invoke(null, null));
        context.Unload();
    }

    // ---- Other shapes of a program ----

    [Fact]
    public void AProgramWithAMemoryOfItsOwnShowsWhatItIsGivenThat()
    {
        using var program = Build("long add(long *p, long n) { long sum = 0; while (n--) sum += *p++; return sum; } long values[] = { 1, 2, 3 };", model: AddressModel.Isolated);

        Assert.Contains("Rilica.Test.Program.Module", PublicTypesOf(program));
        Assert.Contains("Rilica.Runtime.LinearMemory", PublicTypesOf(program));
        Assert.DoesNotContain("Rilica.Runtime.Ops", PublicTypesOf(program));
        var user = program.LoadUser(
            $$"""
            using Rilica.Runtime;
            using Rilica.Test.Program;
            public static class User
            {
                public static long Run()
                {
                    using var memory = LinearMemory.Allocate(4 << 20);
                    Module.Initialize(memory);
                    return Exports.add({{program.AddressOf("values")}}, 3);
                }
            }
            """);
        Assert.Equal(6L, user.GetType("User")!.GetMethod("Run")!.Invoke(null, null));
    }

    [Fact]
    public void AnInstanceIsMadeByItsHost()
    {
        using var program = Build("static int calls; int next(void) { return ++calls; }", compile: static options => options.StateMode = StateMode.Instance);
        var user = program.LoadUser(
            """
            using Rilica.Test.Program;
            public static class User
            {
                public static string Run()
                {
                    State first = Module.Initialize(), second = Module.Initialize();
                    return $"{Exports.next(first)} {Exports.next(first)} {Exports.next(second)}";
                }
            }
            """);
        Assert.Equal("1 2 1", user.GetType("User")!.GetMethod("Run")!.Invoke(null, null));
    }

    [Fact]
    public void AnImportThatNoTypeIsBoundToIsTheCallersToGive()
    {
        using var program = Build("long given(long); long call(long v) { return given(v) + 1; }");
        Assert.Contains("Rilica.Test.Program.Imports", PublicTypesOf(program));
        program.BindImport("env", "given", typeof(StaticLinkTests).GetMethod(nameof(Given))!);
        Assert.Equal(31, program.Call<long>("call", 3L));
    }

    public static long Given(long value) => value * 10;

    // ---- The lines of the source ----

    // (noinline: the JIT may put a function into the export of its name, whose frame has no line)
    [Theory]
    [InlineData(DebugInformation.Portable)]
    [InlineData(DebugInformation.Embedded)]
    public void AStackTraceHasTheLinesOfTheSource(DebugInformation debug)
    {
        using var program = Build(
            """
            long describe(long which, char *to, long size);
            __attribute__((noinline)) long inner(long v) {
                long sum = v;
                for (long i = 0; i < v; i++) sum += describe(i, 0, 0);
                sum += describe(-1, 0, 0);
                return sum * 3;
            }
            __attribute__((noinline)) long outer(long v) {
                return inner(v) +
                    inner(v + 1);
            }
            """,
            Host("""
            namespace Test.Host
            {
                public static class Imports
                {
                    public static long describe(long which, long to, long size) => which < 0 ? throw new System.InvalidOperationException("stop") : which;
                }
            }
            """),
            options => options.DebugInformation = debug,
            ["-O1", "-g"]);

        var error = Assert.Throws<InvalidOperationException>(() => program.Call("outer", 3L));
        var frames = new StackTrace(error, fNeedFileInfo: true).GetFrames();
        Assert.Equal(["describe", "inner", "outer"], frames.Take(3).Select(static frame => frame.GetMethod()!.Name));
        Assert.Equal([0, 5, 9], frames.Take(3).Select(static frame => frame.GetFileLineNumber()));
        Assert.Equal("input.c", Path.GetFileName(frames[1].GetFileName()));
    }

    // ---- What cannot be done ----

    [Fact]
    public void TellsAnAssemblyThatItIsNotGiven()
    {
        Assert.Contains("Rilica.Runtime", Assert.Throws<CompileException>(() => Build(Sorting, compile: static options => options.References.Clear())).Message);
        Assert.Contains("Other.Host", Assert.Throws<CompileException>(() =>
            Build(Describing, compile: static options => options.ImportBindings["env"] = new ImportBinding("Other.Host", "Other.Host.Imports"))).Message);
    }

    [Theory]
    [InlineData("""namespace Test.Host { class Loaded { [System.Runtime.CompilerServices.ModuleInitializer] internal static void Run() { } } }""", "module initializer")]
    [InlineData("""[assembly: System.Runtime.CompilerServices.DisableRuntimeMarshalling]""", "DisableRuntimeMarshalling")]
    [InlineData("""[assembly: System.Runtime.CompilerServices.ReferenceAssembly]""", "which has no code")]
    public void RefusesAnAssemblyThatIsMoreThanItsTypes(string source, string expected)
    {
        var host = Host(source + " namespace Test.Host { public static class Imports { public static long describe(long which, long to, long size) => 0; } }");
        var error = Assert.Throws<CompileException>(() => Build(Describing, host));
        Assert.Contains("Test.Host.dll cannot be put into the program's assembly", error.Message);
        Assert.Contains(expected, error.Message);
    }

    [Fact]
    public void TellsARuntimeThatIsNotTheOneOfTheCompiler()
    {
        // One that has the types, and not all that the compiler calls
        byte[] old = CSharp.CompileLibrary("Rilica.Runtime", """
            namespace Rilica.Runtime
            {
                public sealed class LinearMemory { }
                public static class Ops { public static nint CreateImage(nint image, int size) => 0; }
                public sealed class FunctionTable { public FunctionTable(int size) { } }
            }
            """);
        var error = Assert.Throws<CompileException>(() => Build("int next(int v) { return v + 1; }", compile: options =>
        {
            options.References.Clear();
            options.References.Add(ReferenceAssembly.Read(old, "old.dll"));
        }));
        Assert.Contains("old.dll does not have Rilica.Runtime.", error.Message);
        Assert.Contains("not of one version", error.Message);
    }

    [Fact]
    public void RefusesWhatDoesNotGoTogether()
    {
        Assert.Contains("Rulidot", Assert.Throws<CompileException>(() => Build(Sorting, compile: static options => options.Host = HostKind.Rulidot, model: AddressModel.Isolated)).Message);
        Assert.Contains("static link", Assert.Throws<CompileException>(() => Build(Sorting, compile: static options =>
        {
            options.StaticLink = false;
            options.PublicTypes.Add("Rilica.Runtime.LinearMemory");
        })).Message);
    }

    // ---- The code ----

    [Fact]
    public void KnowsTheOperandOfEveryInstruction()
    {
        foreach (var op in typeof(OpCodes).GetFields(BindingFlags.Public | BindingFlags.Static).Select(static field => (OpCode)field.GetValue(null)!))
        {
            if (op.OpCodeType == OpCodeType.Nternal)
            {
                continue;
            }

            // The instruction, with an operand of ones, and one with a token after it
            int operand = op.OperandType switch
            {
                OperandType.InlineNone => 0,
                OperandType.ShortInlineBrTarget or OperandType.ShortInlineI or OperandType.ShortInlineVar => 1,
                OperandType.InlineVar => 2,
                OperandType.InlineI8 or OperandType.InlineR => 8,
                OperandType.InlineSwitch => 12,
                _ => 4,
            };
            bool hasToken = op.OperandType is OperandType.InlineField or OperandType.InlineMethod or OperandType.InlineSig or OperandType.InlineString or OperandType.InlineTok or OperandType.InlineType;
            byte[] code = new byte[op.Size + operand + 5];
            if (op.Size == 2)
            {
                code[0] = 0xFE;
            }

            code[op.Size - 1] = (byte)op.Value;
            code.AsSpan(op.Size, operand).Fill(1);
            if (op.OperandType == OperandType.InlineSwitch)
            {
                BinaryPrimitives.WriteInt32LittleEndian(code.AsSpan(op.Size), 2);
            }

            code[^5] = (byte)OpCodes.Call.Value;
            int[] expected = hasToken ? [op.Size, code.Length - 4] : [code.Length - 4];
            var (offsets, hasLocalloc) = CodeTokens.In(code);
            Assert.True(expected.SequenceEqual(offsets), op.Name);
            Assert.Equal(op == OpCodes.Localloc, hasLocalloc);
        }
    }
}
