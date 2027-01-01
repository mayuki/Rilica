using System.Globalization;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;

namespace Rilica.Compiler.Profiles;

/// <summary>
/// The profile of an assembly for .NET's compilers ahead of time, from the counts that .NET writes of a run of it: a method is compiled with
/// counters in it at first, for the JIT to know what it does when it compiles the method again.
/// </summary>
/// <remarks>
/// The settings are ones that .NET has for its own tests. The releases 10.0 and 11.0 have them (<c>clrconfigvalues.h</c>, and <c>WritePgoData</c> of
/// <c>pgo.cpp</c>), and where one has not, there are no counts.
/// </remarks>
public static class MeasuredProfile
{
    /// <summary>The environment in which a process of .NET counts, and writes its counts to a file when it ends.</summary>
    public static IReadOnlyDictionary<string, string> VariablesOf(string file) => new Dictionary<string, string>
    {
        ["DOTNET_WritePGOData"] = "1",
        ["DOTNET_PGODataPath"] = file,
        ["DOTNET_TieredCompilation"] = "1",
        ["DOTNET_TieredPGO"] = "1",
        ["DOTNET_TC_QuickJit"] = "1",
        ["DOTNET_TC_QuickJitForLoops"] = "1",

        // Each method is to stay as it is compiled first: one that is compiled again has no counters
        ["DOTNET_TieredPGO_InstrumentOnlyHotCode"] = "0",
        ["DOTNET_TC_CallCounting"] = "0",

        // And so is one that is left running: a loop is otherwise counted for its first 10,000 or so turns (a number in hexadecimal digits)
        ["DOTNET_OSR_HitLimit"] = "7FFFFFFF",
        ["DOTNET_JitCollect64BitCounts"] = "1",
    };

    /// <summary>Writes the profile of an assembly (<c>.mibc</c>).</summary>
    /// <param name="image">The file of the assembly.</param>
    /// <param name="counts">What .NET wrote of a process that ran the assembly.</param>
    /// <param name="output">Receives the profile, and nothing if there are no counts of the assembly.</param>
    /// <returns>How many methods of the assembly have counts.</returns>
    public static int Write(ReadOnlySpan<byte> image, TextReader counts, Stream output)
    {
        using var file = new PEReader([.. image]);
        var assembly = file.GetMetadataReader();
        var methods = new Dictionary<(string Name, int CodeSize), MethodDefinitionHandle>();
        foreach (var handle in assembly.MethodDefinitions)
        {
            var method = assembly.GetMethodDefinition(handle);
            var type = assembly.GetTypeDefinition(method.GetDeclaringType());
            if (method.RelativeVirtualAddress == 0 || method.GetGenericParameters().Count > 0 || type.GetGenericParameters().Count > 0)
            {
                continue;
            }

            // (.NET writes the signature as well, but in a notation of its own. Of two methods that only it tells apart neither is taken)
            var key = ($"{NameOf(assembly, type)}.{assembly.GetString(method.Name)}", file.GetMethodBody(method.RelativeVirtualAddress).GetILReader().Length);
            methods[key] = methods.ContainsKey(key) ? default : handle;
        }

        var counted = new List<(MethodDefinitionHandle Method, CountedWay[] Ways)>();
        var places = new Dictionary<MethodDefinitionHandle, int>();
        foreach (var (name, codeSize, ways) in Read(counts))
        {
            if (ways.Length == 0 || !methods.TryGetValue((name, codeSize), out var method) || method.IsNil)
            {
                continue;
            }

            if (places.TryAdd(method, counted.Count))
            {
                counted.Add((method, ways));
            }
            else if (counted[places[method]].Ways is var others && others.Select(static way => (way.From, way.To)).SequenceEqual(ways.Select(static way => (way.From, way.To))))
            {
                // (a process that has loaded the assembly several times has as many of each method)
                counted[places[method]] = (method, [.. others.Zip(ways, static (one, other) => one with { Count = one.Count + other.Count })]);
            }
        }

        if (counted.Count > 0)
        {
            ProfileWriter.Write(assembly, counted, output);
        }

        return counted.Count;
    }

    /// <summary>The name of a type as .NET writes it: one in another type is behind its name and a plus sign.</summary>
    private static string NameOf(MetadataReader assembly, TypeDefinition type)
    {
        string name = assembly.GetString(type.Name);
        return type.IsNested ? $"{NameOf(assembly, assembly.GetTypeDefinition(type.GetDeclaringType()))}+{name}"
            : type.Namespace.IsNil ? name
            : $"{assembly.GetString(type.Namespace)}.{name}";
    }

    /// <summary>
    /// Reads the counts as .NET writes them: for each method a line with the size of its CIL, one with its name, and then its records, each a line
    /// that says what is counted and a line of its own for every number.
    /// </summary>
    private static IEnumerable<(string Name, int CodeSize, CountedWay[] Ways)> Read(TextReader counts)
    {
        string? name = null;
        int codeSize = 0;
        var ways = new List<CountedWay>();
        while (counts.ReadLine() is { } line)
        {
            switch (line.Split(' ', StringSplitOptions.RemoveEmptyEntries))
            {
                case ["@@@", "codehash", _, "methodhash", _, "ilSize", var size, ..]:
                    if (name is not null)
                    {
                        yield return (name, codeSize, [.. ways]);
                    }

                    (name, codeSize) = (null, int.Parse(size.AsSpan("0x".Length), NumberStyles.HexNumber, CultureInfo.InvariantCulture));
                    ways.Clear();
                    break;
                case ["MethodName:", ..]:
                    name = line["MethodName: ".Length..];
                    break;

                // Ways between blocks, with numbers of 32 bits and of 64, whose low half is first (PgoInstrumentationKind). The JIT counts types too
                case ["Schema", "InstrumentationKind", "385" or "386", "ILOffset", var from, "Count", "1", "Other", var to]:
                    string[] halves = (counts.ReadLine() ?? "").Split(' ', StringSplitOptions.RemoveEmptyEntries);
                    long count = uint.Parse(halves[0], CultureInfo.InvariantCulture) | (halves.Length > 1 ? long.Parse(halves[1], CultureInfo.InvariantCulture) << 32 : 0);
                    ways.Add(new(OffsetOf(from), OffsetOf(to), count));
                    break;
            }
        }

        if (name is not null)
        {
            yield return (name, codeSize, [.. ways]);
        }

        // (a block that is from no place in the CIL is at -1, which is written without a sign)
        static int OffsetOf(string number) => unchecked((int)uint.Parse(number, CultureInfo.InvariantCulture));
    }
}
