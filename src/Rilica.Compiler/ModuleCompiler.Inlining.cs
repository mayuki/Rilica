using System.Reflection;
using Microsoft.Extensions.Logging;
using Rilica.Compiler.Emit;
using Rilica.IR;
using Rilica.Linker;

namespace Rilica.Compiler;

// What the methods say to the JIT about inlining (InliningPlan): the facts are gathered as the functions are
// declared and compiled, and the methods are marked once the size of every one is known.
internal sealed partial class ModuleCompiler
{
    private readonly Dictionary<Function, int> _inliningPositions = new(ReferenceEqualityComparer.Instance);
    private readonly List<(InliningFunction Facts, MethodDef Method)> _inlining = [];

    /// <summary>The function whose body is being compiled: its calls are what the tokens are asked for.</summary>
    private InliningFunction? _compiling;

    private InliningSummary _inliningSummary;

    private void DeclareForInlining(Function function, MethodDef method, int parameters)
    {
        _inliningPositions[function] = _inlining.Count;
        _inlining.Add((new InliningFunction
        {
            Name = method.Name,
            Parameters = parameters,
            IsNever = function.IsNoInline || function.IsCold,
        }, method));
    }

    private void NoteCall(Function callee)
    {
        _compiling?.Calls.Add(_inliningPositions[callee]);
    }

    /// <summary>
    /// Notes a tail call in the function being compiled, which the JIT inlines nowhere for it. It inlines nothing at the
    /// call either: a callee that is known has a copy that is not inlined.
    /// </summary>
    public void NoteTailCall(Function? callee = null)
    {
        if (_compiling is not null)
        {
            _compiling.IsNever = true;
        }

        if (callee is not null)
        {
            _inlining[_inliningPositions[callee]].Facts.IsAddressTaken = true;
        }
    }

    /// <summary>Notes that the function being compiled is inlined nowhere: a jump goes back to its own method.</summary>
    public void NoteNeverInlined()
    {
        if (_compiling is not null)
        {
            _compiling.IsNever = true;
        }
    }

    /// <summary>Notes the bytes that the function being compiled has on the stack of the thread.</summary>
    public void NoteFrame(long size)
    {
        if (_compiling is not null)
        {
            _compiling.FrameSize = size;
        }
    }

    private void NoteHelperCall()
    {
        if (_compiling is not null)
        {
            _compiling.Helpers++;
        }
    }

    /// <summary>
    /// Counts the calls of each function, for <see cref="HasTooManyLocals"/>, and marks those that are not only called by name.
    /// </summary>
    private void CountCallSites()
    {
        // What a pointer or the host calls has a copy that is not inlined
        foreach (var entry in Program.Table)
        {
            MarkAddressTaken(entry);
        }

        foreach (var export in Program.FunctionExports)
        {
            MarkAddressTaken(export.Target);
        }

        if (!UsesHostAddresses)
        {
            return;
        }

        foreach (var function in _inliningPositions.Keys)
        {
            foreach (var call in function.Blocks.SelectMany(static block => block.Instructions).OfType<CallInst>())
            {
                var target = call.Callee switch
                {
                    Function callee => Program.ResolveFunction(callee),
                    GlobalAlias alias => Program.ResolveFunction(alias),
                    _ => null,
                };
                if (target is DefinedFunction defined)
                {
                    _inlining[_inliningPositions[defined.Function]].Facts.CallSites++;
                }
            }
        }
    }

    /// <summary>
    /// Whether the function that was just compiled, with a local for each value, is better off with locals that values share:
    /// where that many keep the JIT from inlining into its method, and where the JIT would not inline the method itself for them.
    /// </summary>
    /// <param name="method">The function's method.</param>
    /// <param name="notShared">How many locals fewer it would have.</param>
    private bool HasTooManyLocals(MethodDef method, int notShared)
    {
        var (facts, options) = (_compiling!, Options.Inlining);
        int locals = method.LocalCount;
        if (notShared == 0 || method.Body is null)
        {
            return false;
        }

        if (InliningPlan.OwnLocals(facts, locals) > options.RootLocalsNotShared)
        {
            return true;
        }

        // (with fewer locals the code is a little shorter: the first four are named in one byte and not in two)
        int code = method.Body.Code.Length * 15 / 16;
        return options.Enabled && !facts.IsNever &&
            locals > InliningPlan.MostOfAnInlinee && locals - notShared <= InliningPlan.MostOfAnInlinee &&
            (code <= options.Small || (code <= options.OneCall && facts is { CallSites: 1, IsAddressTaken: false }));
    }

    /// <summary>Marks the methods with what is decided for their functions. Every body is compiled by now.</summary>
    private void PlanInlining()
    {
        var functions = new InliningFunction[_inlining.Count];
        for (int i = 0; i < functions.Length; i++)
        {
            var (facts, method) = _inlining[i];
            facts.CodeSize = method.Body!.Code.Length;
            facts.Locals = method.LocalCount;
            functions[i] = facts;
        }

        _inliningSummary = InliningPlan.Decide(functions, Options.Inlining);
        foreach (var (facts, method) in _inlining)
        {
            method.ImplAttributes |= facts.Decision switch
            {
                InliningDecision.Inline => MethodImplAttributes.AggressiveInlining,
                InliningDecision.Never => MethodImplAttributes.NoInlining,
                _ => 0,
            };
        }

        if (_inliningSummary.OverBudget > 0)
        {
            _logger.LogWarning(
                "Methods estimated to come to more than {Budget} locals with what is inlined into them, where the JIT may stop inlining: {Count}, the largest '{Name}' with {Locals}",
                Options.Inlining.RootLocals, _inliningSummary.OverBudget, _inliningSummary.Largest, _inliningSummary.LargestLocals);
        }
    }

    private void MarkAddressTaken(FunctionTarget? target)
    {
        if (target is DefinedFunction defined && _inliningPositions.TryGetValue(defined.Function, out int position))
        {
            _inlining[position].Facts.IsAddressTaken = true;
        }
    }
}
