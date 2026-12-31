using System.Text;

namespace Rilica.Compiler;

/// <summary>One thing of a program that the compiler does not compile, and the function that has it.</summary>
/// <param name="Module">The source file of the function, or without debug information the name its module was read under.</param>
/// <param name="Function">The function's symbol.</param>
/// <param name="Message">What is not compiled.</param>
/// <param name="Line">The source line, or 0 where the module has no debug information or the thing is in no one line.</param>
/// <param name="Place">Where it is in an object of machine code, which has no lines (<c>memcpy+0x48</c>), or null.</param>
/// <param name="Note">What there is to say of this one alone, or null: problems of one message are told together.</param>
public sealed record CompileProblem(string Module, string Function, string Message, int Line = 0, string? Place = null, string? Note = null);

/// <summary>How a program is another than the description of its types says.</summary>
public enum TypesError
{
    /// <summary>The error is another.</summary>
    None,

    /// <summary>The description has none of the functions that the program exports.</summary>
    NothingDeclared,

    /// <summary>The description and the program disagree about a function or a variable.</summary>
    Disagreement,
}

/// <summary>Thrown when a program has something the compiler does not compile.</summary>
public sealed class CompileException : Exception
{
    public CompileException(string message)
        : base(message)
    {
    }

    /// <summary>
    /// What the functions of a program have that is not compiled: everything that was found, so that one run says
    /// what a program lacks.
    /// </summary>
    public CompileException(IReadOnlyList<CompileProblem> problems)
        : this(problems, [])
    {
    }

    /// <summary>The same, and what is wrong with the program besides and is of no one function.</summary>
    internal CompileException(IReadOnlyList<CompileProblem> problems, IReadOnlyList<string> others)
        : base(string.Join('\n', (string[])[.. problems.Count > 0 ? [Describe(problems)] : Array.Empty<string>(), .. others]))
    {
        Problems = problems;
    }

    /// <summary>Each function with each thing it has, once; empty for an error that is no function's.</summary>
    public IReadOnlyList<CompileProblem> Problems { get; } = [];

    /// <summary>The functions that neither the program nor its host has, each with the modules that refer to it.</summary>
    public IReadOnlyList<string> UndefinedFunctions { get; init; } = [];

    /// <summary>What is wrong with the description of the types (<see cref="CompilerOptions.Types"/>), for whoever knows how it was made.</summary>
    public TypesError TypesError { get; init; }

    /// <summary>The functions named for one kind of problem before the rest are only counted.</summary>
    private const int FunctionsNamed = 6;

    /// <summary>
    /// The problems by what they are, the most frequent first, each with the number of functions that have it and
    /// the first of them.
    /// </summary>
    private static string Describe(IReadOnlyList<CompileProblem> problems)
    {
        var groups = problems
            .GroupBy(static p => p.Message, StringComparer.Ordinal)
            .Select(static g => (Message: g.Key, Problems: g.ToList()))
            .OrderByDescending(static g => g.Problems.Count)
            .ThenBy(static g => g.Message, StringComparer.Ordinal)
            .ToList();
        int functions = problems.Select(static p => (p.Module, p.Function)).Distinct().Count();

        var text = new StringBuilder();
        text.Append($"{functions} function{(functions == 1 ? " has" : "s have")} what is not supported ({groups.Count} kind{(groups.Count == 1 ? "" : "s")}):");
        foreach (var (message, group) in groups)
        {
            text.Append($"\n  {message}\n      in ");
            for (int i = 0; i < group.Count && i < FunctionsNamed; i++)
            {
                var problem = group[i];
                text.Append(i == 0 ? "" : ", ").Append(problem.Function).Append(" (").Append(problem.Module);
                if (problem.Line > 0)
                {
                    text.Append(':').Append(problem.Line);
                }

                if (problem.Place is not null)
                {
                    text.Append(", ").Append(problem.Place);
                }

                if (problem.Note is not null)
                {
                    text.Append(": ").Append(problem.Note);
                }

                text.Append(')');
            }

            if (group.Count > FunctionsNamed)
            {
                text.Append($", and {group.Count - FunctionsNamed} more");
            }
        }

        return text.ToString();
    }
}
