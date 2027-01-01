using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging;
using Rilica.Compiler.Types;

namespace Rilica.Cli.Toolchain.Types;

/// <summary>Which headers are read, and how.</summary>
internal sealed record HeaderRequest
{
    /// <summary>The paths of the headers, in the order in which a program would include them.</summary>
    public required IReadOnlyList<string> Headers { get; init; }

    /// <summary>What a build gives the C compiler to read them: <c>-DNAME</c>, <c>-Iinclude</c>.</summary>
    public IReadOnlyList<string> Flags { get; init; } = [];

    /// <summary>How the user gives <see cref="Flags"/>, for the message of headers that need some.</summary>
    public required string WayOfFlags { get; init; }

    /// <summary>The directory from which the paths are.</summary>
    public required string Directory { get; init; }

    public required string Clang { get; init; }

    /// <summary>The version of <see cref="Clang"/>, for the description.</summary>
    public string? ClangVersion { get; init; }

    /// <summary>The directory of the C library.</summary>
    public required string Sysroot { get; init; }

    /// <summary>What clang may take for the values of the macros (OpenSSL's 10,000 need 2 seconds and 64 MB), which is no reason to have no types.</summary>
    public ClangProcess.Limit LimitOfMacros { get; init; } = new(TimeSpan.FromMinutes(1), 1L << 29);
}

/// <summary>
/// Makes a description of what C headers declare, with the C compiler of the build: it is asked for the types of the functions, and for
/// the layout of every structure that they lead to. The library's own headers are those that are no system headers to clang.
/// </summary>
internal sealed partial class HeaderReader
{
    /// <summary>The structure that clang declares by itself for <c>va_list</c>.</summary>
    private const string VariableArguments = "__va_list";

    private readonly HeaderRequest _request;
    private readonly ILogger _logger;
    private readonly ClangProcess _clang;

    /// <summary>The C that includes the headers.</summary>
    private readonly string _includes;

    /// <summary>All macros of the headers, of whatever file.</summary>
    private readonly MacroList _macros = new();

    /// <summary>The files that are the library's.</summary>
    private readonly OrderedDictionary<string, bool> _ownFiles = new(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);

    /// <summary>What the newest run of clang declared.</summary>
    private ClangDeclarations _declarations = new([]);

    /// <summary>The types that the description gets.</summary>
    private readonly List<FoundType> _types = [];
    private readonly HashSet<string> _namesOfTypes = new(StringComparer.Ordinal);
    private readonly Dictionary<string, FoundType> _typesByTag = new(StringComparer.Ordinal);
    private readonly Dictionary<string, FoundType> _typesByTypedef = new(StringComparer.Ordinal);

    /// <summary>The types that only an expression names, by the numbers of the newest run.</summary>
    private readonly Dictionary<ulong, FoundType> _typesByExpression = [];

    /// <summary>The types of functions that the description gets, in the order in which something has led to them.</summary>
    private readonly OrderedDictionary<string, DescribedFunctionType> _functionTypes = new(StringComparer.Ordinal);

    /// <summary>The names in <see cref="_functionTypes"/> of those that a typedef names.</summary>
    private readonly Dictionary<string, string> _functionTypesByTypedef = new(StringComparer.Ordinal);

    /// <summary>The integers of the target.</summary>
    private readonly Dictionary<string, BasicType> _numbers = new(StringComparer.Ordinal)
    {
        ["void"] = BasicType.Void,
        ["_Bool"] = BasicType.Bool,
        ["bool"] = BasicType.Bool, // (its name in C23)
        ["signed char"] = BasicType.I8,
        ["unsigned char"] = BasicType.U8,
        ["float"] = BasicType.F32,
        ["double"] = BasicType.F64,
    };

    /// <summary>A structure, union, or enumeration that the description gets.</summary>
    /// <param name="Name">Its name in the description.</param>
    /// <param name="Expression">What <c>__typeof__</c> takes for it.</param>
    /// <param name="NamesInExpression">The names that are the header's in <paramref name="Expression"/>.</param>
    /// <param name="Order">Its place among all declarations.</param>
    /// <param name="Definition">What it is made of, or null for one that is not defined.</param>
    private sealed record FoundType(string Name, string Expression, string[] NamesInExpression, int Order, AstNode? Definition)
    {
        public string? Tag { get; init; }
        public string? Typedef { get; init; }

        /// <summary>Whether neither a tag nor a typedef names it, so that a run of clang has to be asked which one it is.</summary>
        public bool IsNamedByExpression => Tag is null && Typedef is null;

        public DescribedType? Description { get; set; }
        public DescribedType DescriptionOrOpaque => Description ?? new DescribedOpaque { Tag = Tag, Typedef = Typedef };
    }

    /// <summary>Where a type is that has no name.</summary>
    /// <param name="Name">The name that it gets by its place.</param>
    /// <param name="Expression">
    /// An expression that has it as its type, by which it is found again in other runs of clang, or null. A type of functions needs none:
    /// all that is to be known of it is in the run that leads to it.
    /// </param>
    private readonly record struct Place(string Name, string? Expression = null, params string[] NamesInExpression)
    {
        /// <summary>The place of what a pointer points to, or of an element.</summary>
        public Place Element => Expression is null ? this : this with { Expression = $"({Expression})[0]" };
    }

    private HeaderReader(HeaderRequest request, ILogger logger)
    {
        _request = request;
        _logger = logger;
        _clang = new ClangProcess(request.Clang, request.Sysroot, request.Flags, request.Directory, logger);
        _includes = string.Concat(request.Headers.Select(header => $"#include \"{PathInC(header)}\"\n"));
    }

    /// <summary>Reads the headers.</summary>
    /// <exception cref="ToolchainException">A header is not there, or clang does not take it.</exception>
    public static TypeDescription Read(HeaderRequest request, ILogger logger) => new HeaderReader(request, logger).ReadAsync().GetAwaiter().GetResult();

    private string PathInC(string header)
    {
        string path = Path.GetFullPath(header, _request.Directory);
        return
            !File.Exists(path) ? throw new ToolchainException($"there is no header {header}") :
            path.AsSpan().ContainsAny("\"\r\n") ? throw new ToolchainException($"the path of the header {header} has a character that C does not allow there") :
            OperatingSystem.IsWindows() ? path.Replace('\\', '/') : path;
    }

    private async Task<TypeDescription> ReadAsync()
    {
        // (two processors are cheaper than two waits)
        var preprocessed = _clang.Preprocess(_includes);
        var described = _clang.Describe(_includes);
        await Task.WhenAll(preprocessed, described);
        ThrowForErrors([.. preprocessed.Result.Errors, .. described.Result.Errors]);
        if (!ReadPreprocessed(preprocessed.Result.Output.Span))
        {
            throw DoesNotRead();
        }

        // (the values of the macros need nothing of what follows, and so no time of their own)
        var macros = _macros.FindCandidates(IsOwn);
        var values = ValuesOf(macros);
        _declarations = DeclarationsOf(described.Result);

        var functions = FindFunctions();
        var variables = FindVariables();
        FindOwnTypes();
        var enumerators = FindEnumeratorsWithoutType();

        // The functions and what is known of the types are asked for first, and then what that has led to, until there is nothing new
        var describedFunctions = new OrderedDictionary<string, DescribedFunction>(StringComparer.Ordinal);
        var describedVariables = new OrderedDictionary<string, CType>(StringComparer.Ordinal);
        var skipped = new OrderedDictionary<string, string>(StringComparer.Ordinal);
        var constants = new OrderedDictionary<string, DescribedConstant>(StringComparer.Ordinal);
        DescribedAbi? abi = null;
        for (int asked = 0, run = 1; abi is null || asked < _types.Count; run++)
        {
            var probe = new Probe(_includes);
            for (int i = 0; i < asked; i++)
            {
                AskWhich(probe, i);
            }

            if (run == 1)
            {
                AskAboutTarget(probe);
                AskAll(functions, "function", static function => function.Name);
                AskAll(variables, "variable", static variable => variable.Name);
                for (int i = 0; i < enumerators.Count; i++)
                {
                    probe.AskNumber($"constant_{i}", enumerators[i], enumerators[i]);
                }
            }

            int end = _types.Count;
            for (int i = asked; i < end; i++)
            {
                AskWhich(probe, i);
                AskAboutType(probe, i);
            }

            var answers = await Ask(probe);
            for (int i = 0; i < end; i++)
            {
                if (_types[i].IsNamedByExpression && answers.TypeOf($"type_{i}") is { } type && ClangTypes.Strip(type)?.Declaration is { } declaration)
                {
                    _typesByExpression[declaration.Id] = _types[i];
                }
            }

            if (run == 1)
            {
                abi = ReadTarget(answers);
                FindOwnTypesOfFunctions();
                for (int i = 0; i < functions.Count; i++)
                {
                    if (Describe(functions[i], answers.TypeOf($"function_{i}"), out string problem) is { } function)
                    {
                        describedFunctions[functions[i].Symbol] = function;
                    }
                    else
                    {
                        skipped[functions[i].Symbol] = problem;
                    }
                }

                for (int i = 0; i < variables.Count; i++)
                {
                    if (TryDescribeWithArrays(answers.TypeOf($"variable_{i}"), new Place(variables[i].Name), isVariable: true, out var type, out string problem))
                    {
                        describedVariables[variables[i].Symbol] = type;
                    }
                    else
                    {
                        _logger.LogInformation("The variable {Name} has no type: {Problem}", variables[i].Symbol, problem);
                    }
                }

                for (int i = 0; i < enumerators.Count; i++)
                {
                    if (answers.NumberOf($"constant_{i}") is { } value)
                    {
                        constants[enumerators[i]] = new DescribedConstant(ConstantOf(value));
                    }
                }
            }

            for (int i = asked; i < end; i++)
            {
                _types[i].Description = DescribeType(i, answers);
            }

            asked = end;

            void AskAll(List<Linked> symbols, string kind, Func<Linked, string> nameOf)
            {
                for (int i = 0; i < symbols.Count; i++)
                {
                    probe.AskType($"{kind}_{i}", nameOf(symbols[i]), nameOf(symbols[i]));
                }
            }
        }

        // (an enumeration that turned out to be the type of a field has its enumerators itself)
        foreach (string member in _types.Where(static type => type.IsNamedByExpression).SelectMany(static type => type.Description is DescribedEnum of ? of.Members.Keys : []))
        {
            constants.Remove(member);
        }

        // (a macro with the name of an enumerator is what C has after the headers, also where it is no constant)
        foreach (string member in constants.Keys.Where(_macros.IsReplaced).ToList())
        {
            constants.Remove(member);
        }

        int constantMacros = 0;
        foreach (var macro in await values)
        {
            if (ConstantOf(macro) is { } value)
            {
                constants[macro.Name] = new DescribedConstant(value);
                constantMacros++;
            }
        }

        var description = new TypeDescription
        {
            Name = string.Join(", ", _request.Headers.Select(static header => Path.GetFileName(header))),
            Target = Sysroot.Target,
            Abi = abi,
            Source = SourceOf(),
            Functions = describedFunctions,
            Variables = describedVariables,
            Types = TypesInOrder(static type => type.DescriptionOrOpaque),
            Constants = constants,
            Skipped = skipped,
        };
        description = WithoutValuesThatAreTooLarge(WithoutFieldsThatDoNotFit(description));
        description.Check();
        Tell(description);
        if (macros.Count > 0)
        {
            _logger.LogInformation("{Constants} of the {Macros} macros that can have a value are constants", constantMacros, macros.Count);
        }

        return description;
    }

    private static OrderedDictionary<string, TValue> InOrder<T, TValue>(IEnumerable<T> items, Func<T, string> key, Func<T, TValue> value)
    {
        var entries = new OrderedDictionary<string, TValue>(StringComparer.Ordinal);
        foreach (var item in items)
        {
            entries.Add(key(item), value(item));
        }

        return entries;
    }

    /// <summary>The types for the description: those with a layout as they are declared, and after them those of functions.</summary>
    private OrderedDictionary<string, DescribedType> TypesInOrder(Func<FoundType, DescribedType> describe)
    {
        var types = InOrder(_types.OrderBy(static type => type.Order), static type => type.Name, describe);
        foreach (var (name, type) in _functionTypes)
        {
            types.Add(name, type);
        }

        return types;
    }

    private async Task<Probe.Answers> Ask(Probe probe)
    {
        // (the headers have no errors; what the questions have is that something is not answered)
        var result = await _clang.Describe(probe.ToString());
        foreach (string error in result.Errors)
        {
            _logger.LogInformation("{Error}", error);
        }

        _declarations = DeclarationsOf(result);
        _typesByExpression.Clear();
        return new Probe.Answers(_declarations.Nodes);
    }

    private ClangDeclarations DeclarationsOf(ClangProcess.Result result)
    {
        try
        {
            return new ClangDeclarations(ClangAst.Read(result.Output.Span));
        }
        catch (JsonException)
        {
            throw DoesNotRead();
        }
    }

    /// <summary>Why clang has ended without an error, and has written something else than what it was asked for.</summary>
    private ToolchainException DoesNotRead() =>
        new($"clang does something else than read the headers with one of these options: {Shell.Line(_request.Flags)}");

    private void ThrowForErrors(IReadOnlyList<string> errors)
    {
        if (errors.Count > 0)
        {
            const int Told = 3;
            var told = errors.Distinct().ToList();
            throw new ToolchainException(
                $"clang cannot read the headers:\n  {string.Join("\n  ", told.Take(Told))}{(told.Count > Told ? $"\n  and {told.Count - Told} more errors" : "")}\n" +
                $"  note: they may need options of the build, such as -I or -D: {_request.WayOfFlags} gives them to clang");
        }
    }

    // ---- The library's own files ----

    /// <summary>
    /// Finds the macros, and the files that are the library's in the marks of the preprocessor (<c># 12 "zlib.h" 1</c>). A <c>3</c> after the
    /// name marks a system header: one of the C library, of clang, or from a directory of <c>-isystem</c>.
    /// </summary>
    /// <returns>Whether there are any marks, without which the functions of all files but the ones that are named would be missing.</returns>
    private bool ReadPreprocessed(ReadOnlySpan<byte> preprocessed)
    {
        // (what is named is meant, also if another of the headers includes it by way of a directory of -isystem)
        foreach (string header in _request.Headers)
        {
            _ownFiles.TryAdd(FullPathOf(header), true);
        }

        string? file = null;
        foreach (var range in preprocessed.Split((byte)'\n'))
        {
            var line = preprocessed[range];
            if (_macros.TryRead(line, file ?? "") || !line.StartsWith("# "u8) || line.Length < 3 || !char.IsAsciiDigit((char)line[2]) || line.IndexOf((byte)'"') is not (> 0 and var open) || line.LastIndexOf((byte)'"') is var close && close == open)
            {
                continue;
            }

            file = NameInMark(line[(open + 1)..close]);
            if (!file.StartsWith('<') && line[(close + 1)..].IndexOf((byte)'3') < 0)
            {
                _ownFiles.TryAdd(FullPathOf(file), true);
            }
        }

        return file is not null;
    }

    /// <summary>The name in a mark, in which bytes that are no letters are written as in a string of C.</summary>
    private static string NameInMark(ReadOnlySpan<byte> text)
    {
        var bytes = new List<byte>(text.Length);
        for (int i = 0; i < text.Length; i++)
        {
            if (text[i] != '\\' || i + 1 == text.Length)
            {
                bytes.Add(text[i]);
            }
            else if (i + 3 < text.Length && text[i + 1] is >= (byte)'0' and <= (byte)'3')
            {
                bytes.Add((byte)(((text[i + 1] - '0') << 6) | ((text[i + 2] - '0') << 3) | (text[i + 3] - '0')));
                i += 3;
            }
            else
            {
                bytes.Add(text[++i]);
            }
        }

        return Encoding.UTF8.GetString([.. bytes]);
    }

    private string FullPathOf(string file) => Path.GetFullPath(file, _request.Directory);

    private readonly Dictionary<string, bool> _isOwn = new(StringComparer.Ordinal);

    private bool IsOwn(AstNode node) => node.File is { } file && IsOwn(file);

    private bool IsOwn(string file)
    {
        if (!_isOwn.TryGetValue(file, out bool isOwn))
        {
            _isOwn[file] = isOwn = !file.StartsWith('<') && _ownFiles.ContainsKey(FullPathOf(file));
        }

        return isOwn;
    }

    private DescribedSource SourceOf()
    {
        string root = Path.GetDirectoryName(FullPathOf(_request.Headers[0]))!;
        return new DescribedSource(
            _request.Headers, _request.Flags, _request.ClangVersion, [.. _ownFiles.Keys.Select(file => new DescribedSourceFile(NameOf(file), HashOf(file)))]);

        // (a path that leads out of the directory would tell where the files were)
        string NameOf(string file)
        {
            string relative = Path.GetRelativePath(root, file);
            return Path.IsPathRooted(relative) || relative.Split(Path.DirectorySeparatorChar)[0] == ".." ? Path.GetFileName(file) : relative.Replace('\\', '/');
        }

        static string? HashOf(string file)
        {
            try
            {
                return Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(file)));
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                // (#line names what a header was made from, which need not be there)
                return null;
            }
        }
    }

    // ---- What is declared ----

    /// <summary>A function or a variable that other files can use.</summary>
    /// <param name="Name">Its name in C.</param>
    /// <param name="Symbol">Its name in the object.</param>
    /// <param name="Parameters">
    /// The names of the parameters, null for one that no declaration names, and their types as the first declaration has them. (The type of a
    /// function that clang itself knows, as <c>fread</c>, has others there, which are not the same in all versions.)
    /// </param>
    private sealed record Linked(string Name, string Symbol, List<(string? Name, string? Type)> Parameters);

    private List<Linked> FindFunctions()
    {
        var functions = new OrderedDictionary<string, (Linked Function, bool IsOwn, bool IsForOthers)>(StringComparer.Ordinal);
        foreach (var node in _declarations.Nodes)
        {
            if (node is not { Kind: "FunctionDecl", IsImplicit: false, Name: { } name })
            {
                continue;
            }

            // Of several declarations each may name some parameters. One of them alone makes an inline function one of this file,
            // and it stays static in all if it is so in one
            string symbol = node.SymbolName ?? name;
            if (!functions.TryGetValue(symbol, out var function))
            {
                function = (new Linked(name, symbol, []), false, false);
            }

            int i = 0;
            foreach (var parameter in node.Inner.Where(static inner => inner.Kind == "ParmVarDecl"))
            {
                if (i == function.Function.Parameters.Count)
                {
                    function.Function.Parameters.Add((null, parameter.Type));
                }

                var known = function.Function.Parameters[i];
                function.Function.Parameters[i++] = known with { Name = known.Name ?? (string.IsNullOrEmpty(parameter.Name) ? null : parameter.Name) };
            }

            functions[symbol] = (function.Function, function.IsOwn || IsOwn(node), function.IsForOthers || (node.StorageClass != "static" && (!node.IsInline || node.StorageClass == "extern")));
        }

        return [.. functions.Values.Where(static function => function.IsOwn && function.IsForOthers).Select(static function => function.Function)];
    }

    private List<Linked> FindVariables() =>
    [
        .. _declarations.Nodes.Where(node => node is { Kind: "VarDecl", IsImplicit: false, Name: not null } && node.StorageClass != "static" && IsOwn(node))
            .Select(static node => new Linked(node.Name!, node.SymbolName ?? node.Name!, [])).DistinctBy(static variable => variable.Symbol),
    ];

    /// <summary>Takes the types that the library's headers declare, whether a function has them or not: a program can need any of them.</summary>
    private void FindOwnTypes()
    {
        foreach (var (tag, declared) in _declarations.Tagged)
        {
            if (IsOwn(declared.Definition ?? declared.First))
            {
                FindByTag(tag);
            }
        }

        foreach (var (id, declared) in _declarations.Unnamed)
        {
            if (IsOwn(declared.First) && _declarations.TypedefsOfUnnamed.ContainsKey(id))
            {
                FindUnnamed(id, null);
            }
        }
    }

    /// <summary>
    /// Takes the types of functions that the library's headers name. A program can need any of them too: libcurl has callbacks that only the
    /// variable arguments of a function take.
    /// </summary>
    private void FindOwnTypesOfFunctions()
    {
        // (all of them have their names before one leads to another type, whose name by its place can be that of a typedef further down)
        var found = new List<(string Name, AstNode Function, string Typedef)>();
        foreach (var node in _declarations.Nodes)
        {
            if (node is { Kind: "TypedefDecl", IsImplicit: false, Name: { } name } && !Probe.IsQuestion(name) && IsOwn(node) && node.InnerTypes.LastOrDefault() is { } type &&
                ClangTypes.FunctionOf(type) is var (function, typedef) && !_functionTypesByTypedef.ContainsKey(typedef ?? name))
            {
                found.Add((AddFunctionType(typedef ?? name, null), function, typedef ?? name));
            }
        }

        foreach (var (name, function, typedef) in found)
        {
            DescribeFunctionType(name, function, typedef);
        }
    }

    /// <summary>The enumerators of enumerations that have no name, which are constants and nothing else.</summary>
    private List<string> FindEnumeratorsWithoutType() =>
    [
        .. _declarations.Unnamed.Where(entry => entry.Value.First.Kind == "EnumDecl" && IsOwn(entry.Value.First) && !_declarations.TypedefsOfUnnamed.ContainsKey(entry.Key))
            .SelectMany(static entry => NamesOfEnumerators(entry.Value.First)),
    ];

    private static IEnumerable<string> NamesOfEnumerators(AstNode enumeration) =>
        enumeration.Inner.Where(static inner => inner is { Kind: "EnumConstantDecl", Name: not null }).Select(static inner => inner.Name!);

    // ---- The types by their names ----

    /// <summary>Finds the type that clang means, or null for one that nothing names.</summary>
    /// <param name="type">A <c>RecordType</c> or an <c>EnumType</c>.</param>
    /// <param name="place">Where it is, if that can give it a name.</param>
    private FoundType? Find(AstNode type, Place? place) =>
        type.Declaration is not { } declaration ? null : declaration.Name.Length > 0 ? FindByTag(declaration.Name, type) : FindUnnamed(declaration.Id, place);

    private FoundType FindByTag(string tag, AstNode? type = null)
    {
        if (_typesByTag.TryGetValue(tag, out var found))
        {
            return found;
        }

        // (one that only a prototype declares is another type each time to C, and one to everybody else)
        var declared = _declarations.Tagged.GetValueOrDefault(tag);
        string keyword = declared is null ? (type!.Kind == "EnumType" ? "enum" : "struct") : KeywordOf(declared.First);
        string? typedef = _declarations.TypedefsOfTags.GetValueOrDefault(tag);
        return _typesByTag[tag] = Add(new FoundType(
            TakeName(typedef ?? tag, keyword), $"{keyword} {tag}", [tag], declared?.Order ?? int.MaxValue, declared?.Definition) { Tag = tag, Typedef = typedef });
    }

    private FoundType? FindUnnamed(ulong id, Place? place)
    {
        if (_typesByExpression.TryGetValue(id, out var found))
        {
            return found;
        }

        if (!_declarations.Unnamed.TryGetValue(id, out var declared))
        {
            return null;
        }

        string keyword = KeywordOf(declared.First);
        if (_declarations.TypedefsOfUnnamed.TryGetValue(id, out var named))
        {
            string typedef = named.Typedef;
            if (_typesByTypedef.TryGetValue(typedef, out found))
            {
                return found;
            }

            // (typedef struct { ... } *Handle: the structure is Handle_struct, and Handle a pointer to it)
            return _typesByTypedef[typedef] = Add(named.Depth == 0
                ? new FoundType(TakeName(typedef, keyword), typedef, [typedef], declared.Order, declared.Definition) { Typedef = typedef }
                : new FoundType(
                    TakeName($"{typedef}_{keyword}", keyword), $"(*({typedef} *)0){string.Concat(Enumerable.Repeat("[0]", named.Depth))}", [typedef], declared.Order, declared.Definition));
        }

        return place is { Name: var name, Expression: { } expression, NamesInExpression: var names }
            ? _typesByExpression[id] = Add(new FoundType(TakeName(name, keyword), expression, names, declared.Order, declared.Definition))
            : null;
    }

    /// <summary>Finds a type of functions, and describes it if it is a new one.</summary>
    /// <param name="typedef">The name of the type itself or of a pointer to it, or null if it has none.</param>
    /// <param name="place">Where it is, for the name of one without a typedef.</param>
    /// <returns>The name of the type.</returns>
    private string FindFunctionType(AstNode function, string? typedef, string? place)
    {
        if (typedef is not null && _functionTypesByTypedef.TryGetValue(typedef, out string? found))
        {
            return found;
        }

        string name = AddFunctionType(typedef, place);
        DescribeFunctionType(name, function, typedef);
        return name;
    }

    /// <summary>Gives a new type of functions its name, and its place before those that it leads to.</summary>
    private string AddFunctionType(string? typedef, string? place)
    {
        string name = TakeName(typedef ?? place!, "function");
        if (typedef is not null)
        {
            _functionTypesByTypedef[typedef] = name;
        }

        _functionTypes[name] = new DescribedFunctionType(null, []);
        return name;
    }

    private void DescribeFunctionType(string name, AstNode function, string? typedef) =>
        _functionTypes[name] = (TryDescribeFunctionType(function, name, out string problem) ?? new DescribedFunctionType(null, []) { Problem = problem }) with { Typedef = typedef };

    private DescribedFunctionType? TryDescribeFunctionType(AstNode function, string name, out string problem)
    {
        if (!IsPrototype(function, out problem) || !TryDescribeResult(function, name, out var returns, out problem))
        {
            return null;
        }

        var parameters = new List<CType>();
        foreach (var type in function.InnerTypes.Skip(1))
        {
            if (!TryDescribeParameter(type, $"{name}_arg{parameters.Count + 1}", out var parameter, out problem))
            {
                problem = $"parameter {parameters.Count + 1} is {problem}";
                return null;
            }

            parameters.Add(parameter);
        }

        return new DescribedFunctionType(returns, parameters, function.IsVariadic);
    }

    private FoundType Add(FoundType type)
    {
        _types.Add(type);
        return type;
    }

    private static string KeywordOf(AstNode declaration) => declaration.Kind == "EnumDecl" ? "enum" : declaration.Tag ?? "struct";

    /// <summary>
    /// Takes a name for a type. In C a tag can be the name of another type too, and a type of the description's own form can be a name
    /// (<c>struct u8</c>).
    /// </summary>
    private string TakeName(string name, string keyword)
    {
        if (!CType.IsBasicName(name) && _namesOfTypes.Add(name))
        {
            return name;
        }

        for (int i = 1; ; i++)
        {
            string other = i == 1 ? $"{name}_{keyword}" : $"{name}_{keyword}{i}";
            if (_namesOfTypes.Add(other))
            {
                return other;
            }
        }
    }

    // ---- The types of functions and fields ----

    private DescribedFunction? Describe(Linked function, AstNode? type, out string problem)
    {
        problem = "clang does not describe it";
        if (type is null || ClangTypes.Strip(type) is not { } prototype || !IsPrototype(prototype, out problem) || !TryDescribeResult(prototype, function.Name, out var returns, out problem))
        {
            return null;
        }

        var types = prototype.InnerTypes.ToList();
        var parameters = new List<DescribedParameter>();
        var names = new HashSet<string>(function.Parameters.Select(static parameter => parameter.Name).OfType<string>(), StringComparer.Ordinal);
        for (int i = 1; i < types.Count; i++)
        {
            var (given, written) = i <= function.Parameters.Count ? function.Parameters[i - 1] : (null, types[i].Type);
            // (two declarations can give one name to two parameters)
            string name = given is not null && !parameters.Exists(other => other.Name == given) ? given : $"arg{i}";
            while (name != given && !names.Add(name))
            {
                name += "_";
            }

            if (!TryDescribeParameter(types[i], $"{function.Name}_{name}", out var parameter, out problem))
            {
                problem = $"parameter {i}{(given is null ? "" : $" '{given}'")} is {problem}";
                return null;
            }

            // (of a type without a name clang writes where it is, with the path)
            parameters.Add(new DescribedParameter(
                name, parameter, written is null || written.Contains(" at ", StringComparison.Ordinal) ? null : WithoutNullability(written)));
        }

        return new DescribedFunction(returns, parameters, prototype.IsVariadic);
    }

    private static bool IsPrototype(AstNode function, out string problem)
    {
        problem = "it has no prototype";
        return function.Kind == "FunctionProtoType";
    }

    /// <param name="function">The prototype that has the result.</param>
    /// <param name="name">The name of the function or of the type.</param>
    private bool TryDescribeResult(AstNode function, string name, out CType described, out string problem)
    {
        var type = function.InnerTypes.First();
        if ((TryDescribe(type, new Place($"{name}_result"), out described, out problem) || IsVoid(type, out described)) && IsPassed(type, isParameter: false, ref problem))
        {
            return true;
        }

        problem = $"the result is {problem}";
        return false;
    }

    private bool TryDescribeParameter(AstNode type, string place, out CType described, out string problem)
    {
        problem = "";
        return IsVariableArguments(type, out described) || (TryDescribe(type, new Place(place), out described, out problem) && IsPassed(type, isParameter: true, ref problem));
    }

    /// <summary>
    /// Whether a value of a type is passed as one of its description would be: a program has nothing for a structure without members (which can
    /// have a size, of bit-fields without a name), and a transparent union is passed as its first member.
    /// </summary>
    private bool IsPassed(AstNode type, bool isParameter, ref string problem)
    {
        if (ClangTypes.Strip(type) is not { Kind: "RecordType" } record || Find(record, null)?.Definition is not { } definition)
        {
            return true;
        }

        string? found =
            isParameter && definition.Inner.Any(static inner => inner.Kind == "TransparentUnionAttr") ? "a transparent union" :
            ClangDeclarations.FieldsOf(definition).Count == 0 ? "a structure without members" :
            null;
        problem = found ?? problem;
        return found is null;
    }

    /// <summary>
    /// The type without the words that say whether it can be null: from version 22 on, clang adds them itself to the functions of the C
    /// library that it knows, and a description is not to depend on the version.
    /// </summary>
    private static string WithoutNullability(string type) =>
        Nullability.Replace(type, match => match.Index == 0 || match.Index + match.Length == type.Length || type[match.Index - 1] == '*' ? "" : " ");

    [GeneratedRegex(@"(?: *\b_(?:Nonnull|Nullable|Nullable_result|Null_unspecified)\b)+ *")]
    private static partial Regex Nullability { get; }

    private static bool IsVoid(AstNode type, out CType described)
    {
        described = s_void;
        return ClangTypes.Strip(type) is { Kind: "BuiltinType", Type: "void" };
    }

    /// <summary>
    /// Whether a parameter is a <c>va_list</c>: a structure of 32 bytes, which a function is given a pointer to. Of no other place of
    /// one is that so.
    /// </summary>
    private static bool IsVariableArguments(AstNode type, out CType described)
    {
        described = new CType.Pointer(s_void);
        return ClangTypes.Strip(type) is { Kind: "RecordType", Declaration.Name: VariableArguments };
    }

    private static readonly CType s_void = new CType.Basic(BasicType.Void);

    /// <summary>Describes the type of a field or a variable, which can be an array.</summary>
    private bool TryDescribeWithArrays(AstNode? type, Place? place, bool isVariable, out CType described, out string problem)
    {
        described = s_void;
        problem = "clang does not describe it";
        if (type is null || ClangTypes.Strip(type) is not { } stripped)
        {
            return false;
        }

        if (stripped.Kind is not ("ConstantArrayType" or "IncompleteArrayType"))
        {
            return TryDescribe(type, place, out described, out problem);
        }

        if (stripped.Kind == "IncompleteArrayType" ? !isVariable : stripped.Count is <= 0 or > int.MaxValue)
        {
            problem = stripped.Kind == "IncompleteArrayType" ? "an array without a length" : stripped.Count == 0 ? "an array without elements" : "an array that is too large";
            return false;
        }

        if (!TryDescribeWithArrays(stripped.InnerTypes.LastOrDefault(), place?.Element, isVariable: false, out var element, out problem))
        {
            problem = $"an array of what is {problem}";
            return false;
        }

        described = new CType.Array(element, (int)stripped.Count);
        return true;
    }

    /// <summary>Describes the type of a value: of a parameter, a result, or a field.</summary>
    /// <param name="problem">What the type is, if the description has nothing for it.</param>
    private bool TryDescribe(AstNode type, Place? place, out CType described, out string problem)
    {
        described = s_void;
        problem = "of a type that this clang does not describe";
        if (ClangTypes.Strip(type) is not { } stripped)
        {
            return false;
        }

        switch (stripped.Kind)
        {
            case "BuiltinType" when _numbers.TryGetValue(stripped.Type ?? "", out var number) && number != BasicType.Void:
                described = new CType.Basic(number);
                return true;
            case "PointerType":
                described = new CType.Pointer(
                    ClangTypes.FunctionOf(type) is var (function, typedef)
                        ? new CType.Named(FindFunctionType(function, typedef, place?.Name))
                        : DescribePointedTo(stripped.InnerTypes.LastOrDefault(), place?.Element));
                return true;
            case "DecayedType" or "AdjustedType":
                // (the header has an array or a function, and C a pointer to its first element or to the function)
                var original = stripped.InnerTypes.FirstOrDefault();
                described = new CType.Pointer(
                    original is null ? s_void :
                    ClangTypes.FunctionOf(original) is var (taken, name) ? new CType.Named(FindFunctionType(taken, name, place?.Name)) :
                    DescribePointedTo(ClangTypes.Strip(original)?.InnerTypes.LastOrDefault(), place?.Element));
                return true;
            case "EnumType" or "RecordType":
                bool isEnumeration = stripped.Kind == "EnumType";
                string what = isEnumeration ? "an enumeration" : "a structure";
                if (stripped.Declaration is { Name: VariableArguments })
                {
                    problem = "a va_list";
                    return false;
                }

                if (Find(stripped, place) is not { } found)
                {
                    problem = $"{what} without a name";
                    return false;
                }

                described = new CType.Named(found.Name);
                problem = $"{what} without a definition";
                return found.Definition is not null;
            default:
                problem = stripped.Kind switch
                {
                    "BuiltinType" => $"{stripped.Type}",
                    "VectorType" or "ExtVectorType" => "a vector",
                    "ComplexType" => "a complex number",
                    "AtomicType" => "atomic",
                    "ConstantArrayType" or "IncompleteArrayType" => "an array",
                    _ => $"{stripped.Type}",
                };
                return false;
        }
    }

    /// <summary>Describes what a pointer points to. It can be anything: what the description has nothing for is <c>void</c>.</summary>
    private CType DescribePointedTo(AstNode? type, Place? place)
    {
        if (type is null || ClangTypes.Strip(type) is not { } stripped)
        {
            return s_void;
        }

        return stripped.Kind switch
        {
            "RecordType" when stripped.Declaration is { Name: VariableArguments } => s_void,
            "RecordType" or "EnumType" => Find(stripped, place) is { } found ? new CType.Named(found.Name) : s_void,
            "ConstantArrayType" => TryDescribeWithArrays(type, place, isVariable: false, out var array, out _) ? array : s_void,
            _ => TryDescribe(type, place, out var described, out _) ? described : s_void,
        };
    }

    // ---- The questions about the types ----

    /// <summary>Asks which of the types without a name in the new run is one that an expression named in an earlier one.</summary>
    private void AskWhich(Probe probe, int i)
    {
        if (_types[i].IsNamedByExpression)
        {
            probe.AskType($"type_{i}", _types[i].Expression, _types[i].NamesInExpression);
        }
    }

    private void AskAboutType(Probe probe, int i)
    {
        var type = _types[i];
        if (type.Definition is not { } definition)
        {
            return;
        }

        string expression = type.IsNamedByExpression ? $"__typeof__({type.Expression})" : type.Expression;
        probe.AskNumber($"size_{i}", $"sizeof({expression})", type.NamesInExpression);
        if (definition.Kind == "EnumDecl")
        {
            probe.AskNumber($"sign_{i}", $"({expression})-1 < 0");
            int member = 0;
            foreach (string name in NamesOfEnumerators(definition))
            {
                // (clang writes no value for one whose declaration has none)
                probe.AskNumber($"member_{i}_{member++}", name, name);
            }

            return;
        }

        probe.AskNumber($"align_{i}", $"_Alignof({expression})");
        int field = 0;
        foreach (var (name, isBitField) in ClangDeclarations.FieldsOf(definition))
        {
            if (!isBitField)
            {
                probe.AskType($"field_{i}_{field}", $"(({expression} *)0)->{name}", [.. type.NamesInExpression, name]);
                probe.AskNumber($"offset_{i}_{field}", $"__builtin_offsetof({expression}, {name})");
            }

            field++;
        }
    }

    private DescribedType? DescribeType(int i, Probe.Answers answers)
    {
        var type = _types[i];
        if (type.Definition is not { } definition || answers.NumberOf($"size_{i}") is not { } size || size > int.MaxValue)
        {
            return null;
        }

        if (definition.Kind == "EnumDecl")
        {
            if (size > sizeof(long))
            {
                return null;
            }

            var members = new OrderedDictionary<string, Int128>(StringComparer.Ordinal);
            int member = 0;
            foreach (string name in NamesOfEnumerators(definition))
            {
                if (answers.NumberOf($"member_{i}_{member++}") is { } value)
                {
                    members[name] = value;
                }
            }

            return new DescribedEnum(IntegerOf(size, answers.NumberOf($"sign_{i}") == 1), members) { Tag = type.Tag, Typedef = type.Typedef };
        }

        // (an alignment that a typedef gives is of the name, and the size need not be a multiple of it)
        long align = (long)(answers.NumberOf($"align_{i}") ?? 1);
        while ((long)size % align != 0)
        {
            align /= 2;
        }

        var fields = new List<DescribedField>();
        var omitted = new OrderedDictionary<string, string>(StringComparer.Ordinal);
        int field = 0;
        string expression = type.IsNamedByExpression ? $"__typeof__({type.Expression})" : type.Expression;
        foreach (var (name, isBitField) in ClangDeclarations.FieldsOf(definition))
        {
            int number = field++;
            string problem = "a bit-field";
            if (!isBitField &&
                TryDescribeWithArrays(
                    answers.TypeOf($"field_{i}_{number}"), new Place($"{type.Name}_{name}", $"(({expression} *)0)->{name}", [.. type.NamesInExpression, name]), isVariable: false, out var described, out problem) &&
                answers.NumberOf($"offset_{i}_{number}") is { } offset)
            {
                fields.Add(new DescribedField(name, (long)offset, described));
            }
            else
            {
                omitted[name] = problem;
            }
        }

        return new DescribedRecord(definition.Tag == "union", (long)size, align, fields, omitted) { Tag = type.Tag, Typedef = type.Typedef };
    }

    private void AskAboutTarget(Probe probe)
    {
        foreach (string type in s_integers)
        {
            probe.AskNumber($"size_of_{type.Replace(' ', '_')}", $"sizeof({type})");
        }

        probe.AskNumber("size_of_pointer", "sizeof(void *)");
        probe.AskNumber("char_is_signed", "(char)-1 < 0");
    }

    private static readonly string[] s_integers = ["char", "short", "int", "long", "long long"];

    private DescribedAbi ReadTarget(Probe.Answers answers)
    {
        bool charIsSigned = Number("char_is_signed") == 1;
        foreach (string type in s_integers)
        {
            var size = Number($"size_of_{type.Replace(' ', '_')}");
            _numbers[type] = IntegerOf(size, type != "char" || charIsSigned);
            if (type != "char")
            {
                _numbers[$"unsigned {type}"] = IntegerOf(size, isSigned: false);
            }
        }

        return new DescribedAbi((int)Number("size_of_pointer"), (int)Number("size_of_long"), charIsSigned);

        Int128 Number(string question) => answers.NumberOf(question) ?? throw new ToolchainException("clang does not say how large the types of the target are");
    }

    private static BasicType IntegerOf(Int128 size, bool isSigned) => ((int)size, isSigned) switch
    {
        (1, true) => BasicType.I8,
        (1, false) => BasicType.U8,
        (2, true) => BasicType.I16,
        (2, false) => BasicType.U16,
        (4, true) => BasicType.I32,
        (4, false) => BasicType.U32,
        (_, true) => BasicType.I64,
        (_, false) => BasicType.U64,
    };

    /// <summary>The constant for a value, of the first type of C that has it.</summary>
    private static object ConstantOf(Int128 value) =>
        value >= int.MinValue && value <= int.MaxValue ? (int)value :
        value >= 0 && value <= uint.MaxValue ? (uint)value :
        value >= long.MinValue && value <= long.MaxValue ? (long)value :
        (ulong)value;

    private async Task<List<MacroProbe.Answer>> ValuesOf(List<string> macros)
    {
        try
        {
            return await MacroProbe.AskAsync(_clang, _includes, macros, _request.LimitOfMacros);
        }
        catch (Exception problem) when (problem is ToolchainException or JsonException)
        {
            _logger.LogWarning("The macros of the headers do not become constants: {Problem}", problem.Message);
            return [];
        }
    }

    /// <summary>
    /// The constant for a macro, or null for one that stands for something else. An integer has the type that it has in C, which computes with
    /// <c>int</c> where a type is smaller. A string or a floating-point number is one only as it is written, and not as the result of an expression.
    /// </summary>
    private object? ConstantOf(MacroProbe.Answer macro)
    {
        if (macro.Expression is not { } expression || ClangTypes.Strip(expression) is not { } type)
        {
            return null;
        }

        var value = expression.Inner.FirstOrDefault(static inner => !inner.Kind.EndsWith("Type", StringComparison.Ordinal));
        while (value is { Kind: "ParenExpr", Inner: [var inner, ..] })
        {
            value = inner;
        }

        // (1, 2, 3 is a list to who uses the macro, and only here in parentheses an expression, whose value would be 3)
        if (value is null or { Kind: "BinaryOperator", Operator: "," })
        {
            return null;
        }

        BasicType? number = type.Kind == "BuiltinType" && _numbers.TryGetValue(type.Type ?? "", out var found) ? found : null;
        if (ShiftsTooFar(value, number))
        {
            return null;
        }

        return (macro.Number, number) switch
        {
            ({ } of, BasicType.Bool or BasicType.I8 or BasicType.U8 or BasicType.I16 or BasicType.U16 or BasicType.I32) => (int)of,
            ({ } of, BasicType.U32) => (uint)of,
            ({ } of, BasicType.I64) => (long)of,
            ({ } of, BasicType.U64) => (ulong)of,
            ({ } of, _) when type.Kind == "EnumType" => ConstantOf(of),
            (null, BasicType.F32) => Literals.FloatingPointOf(value) is { } single ? (double)(float)single : null,
            (null, BasicType.F64) => Literals.FloatingPointOf(value),
            (null, _) => Literals.TextOf(value),
            _ => null,
        };
    }

    /// <summary>
    /// Whether a number is shifted by as many bits as it has, or by more (<c>1 &lt;&lt; 64</c>). C does not say what that is, and clang gives it a
    /// value without a word.
    /// </summary>
    /// <param name="type">What the expression has as its type.</param>
    private bool ShiftsTooFar(AstNode expression, BasicType? type)
    {
        var pending = new Stack<AstNode>([expression]);
        while (pending.TryPop(out var node))
        {
            if (node is { Kind: "BinaryOperator", Operator: "<<" or ">>", Inner: [_, var count] } && Literals.IntegerOf(count) is { } bits)
            {
                // (inside of the expression, the name of a type can be any)
                bool isNarrow = (node == expression ? type : _numbers.GetValueOrDefault(node.Type ?? "")) is BasicType.I32 or BasicType.U32;
                if (bits < 0 || bits >= (isNarrow ? 32 : 64))
                {
                    return true;
                }
            }

            foreach (var inner in node.Inner)
            {
                pending.Push(inner);
            }
        }

        return false;
    }

    /// <summary>
    /// Leaves out the fields that no type of .NET can have, for which the sizes of all types have to be known: those of an empty structure,
    /// and those that are too large.
    /// </summary>
    private TypeDescription WithoutFieldsThatDoNotFit(TypeDescription description)
    {
        var tooLarge = FindTooLarge();
        return description with { Types = TypesInOrder(WithoutThose) };

        DescribedType WithoutThose(FoundType type)
        {
            if (type.Description is not DescribedRecord record || record.Fields.All(field => ProblemOf(field) is null))
            {
                return type.DescriptionOrOpaque;
            }

            var problems = record.Fields.ToDictionary(static field => field.Name, ProblemOf);
            return record with
            {
                Fields = [.. record.Fields.Where(field => problems[field.Name] is null)],
                Omitted = InOrder(
                    ClangDeclarations.FieldsOf(type.Definition!).Select(field => (field.Name, Problem: problems.GetValueOrDefault(field.Name) ?? record.Omitted.GetValueOrDefault(field.Name))).Where(static field => field.Problem is not null),
                    static field => field.Name,
                    static field => field.Problem!),
            };
        }

        string? ProblemOf(DescribedField field) => description.SizeOf(field.Type) switch
        {
            0 => ProblemOfSize(field.Type, tooLarge) ?? "empty",
            var size when size > TypeDescription.LargestField - field.Offset => "too large for a field of .NET",
            _ => null,
        };
    }

    /// <summary>The types whose size no type of .NET can have, and what they are. The description has them as ones without a definition, to which there can be pointers.</summary>
    private Dictionary<string, string> FindTooLarge() =>
        _types.Where(static type => type is { Definition: not null, Description: null }).ToDictionary(
            static type => type.Name, static type => type.Definition!.Kind == "EnumDecl" ? "an enumeration of more than 64 bits" : "a structure that is too large", StringComparer.Ordinal);

    /// <summary>What a type is if there is no value of it because of its size, or null.</summary>
    private static string? ProblemOfSize(CType type, Dictionary<string, string> tooLarge) => type switch
    {
        CType.Array { Element: var element } => ProblemOfSize(element, tooLarge),
        CType.Named { Name: var name } => tooLarge.GetValueOrDefault(name),
        _ => null,
    };

    /// <summary>Leaves out the functions and variables that have a value of a type that is too large, and what is known of such types of functions.</summary>
    private TypeDescription WithoutValuesThatAreTooLarge(TypeDescription description)
    {
        var tooLarge = FindTooLarge();
        if (tooLarge.Count == 0)
        {
            return description;
        }

        var functions = new OrderedDictionary<string, DescribedFunction>(StringComparer.Ordinal);
        var skipped = new OrderedDictionary<string, string>(description.Skipped, StringComparer.Ordinal);
        foreach (var (name, function) in description.Functions)
        {
            int parameter = function.Parameters.ToList().FindIndex(parameter => ProblemOf(parameter.Type) is not null);
            if (ProblemOf(function.Returns) is { } problem)
            {
                skipped.Add(name, $"the result is {problem}");
            }
            else if (parameter >= 0)
            {
                skipped.Add(name, $"parameter {parameter + 1} '{function.Parameters[parameter].Name}' is {ProblemOf(function.Parameters[parameter].Type)}");
            }
            else
            {
                functions.Add(name, function);
            }
        }

        return description with
        {
            Functions = functions,
            Skipped = skipped,
            Types = InOrder(description.Types, static type => type.Key, type => type.Value is DescribedFunctionType function ? WithoutThose(function) : type.Value),
            Variables = InOrder(description.Variables.Where(variable => ProblemOf(variable.Value) is null), static variable => variable.Key, static variable => variable.Value),
        };

        DescribedFunctionType WithoutThose(DescribedFunctionType function)
        {
            int parameter = function.Parameters.ToList().FindIndex(parameter => ProblemOf(parameter) is not null);
            return
                function.Returns is { } returns && ProblemOf(returns) is { } problem ? new DescribedFunctionType(null, []) { Typedef = function.Typedef, Problem = $"the result is {problem}" } :
                parameter >= 0 ? new DescribedFunctionType(null, []) { Typedef = function.Typedef, Problem = $"parameter {parameter + 1} is {ProblemOf(function.Parameters[parameter])}" } :
                function;
        }

        string? ProblemOf(CType type) => ProblemOfSize(type, tooLarge);
    }

    private void Tell(TypeDescription description)
    {
        if (!_logger.IsEnabled(LogLevel.Information))
        {
            return;
        }

        _logger.LogInformation(
            "{Headers}: {Functions} functions, {Variables} variables, {Types} types, {Constants} constants",
            description.Name, description.Functions.Count, description.Variables.Count, description.Types.Count, description.Constants.Count);
        foreach (var (name, problem) in description.Skipped)
        {
            _logger.LogInformation("{Function} keeps the types of the program: {Problem}", name, problem);
        }

        foreach (var (name, type) in description.Types)
        {
            if (type is DescribedRecord { Omitted.Count: > 0 } record)
            {
                _logger.LogInformation("{Type} is without {Fields}", name, string.Join(", ", record.Omitted.Select(static field => $"{field.Key} ({field.Value})")));
            }
        }
    }
}
