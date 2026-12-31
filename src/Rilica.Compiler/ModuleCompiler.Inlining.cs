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

    /// <summary>Notes that the function being compiled is inlined nowhere: its code is only right in a method of its own.</summary>
    public void NoteNeverInlined()
    {
        if (_compiling is not null)
        {
            _compiling.NeedsOwnMethod = true;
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

    /// <summary>
    /// By the token of a method that the JIT inlines whatever is decided here (<see cref="InliningFunction.Helpers"/>): how many locals it makes for
    /// that, by an estimate (<see cref="MethodLimits.Locals"/>).
    /// </summary>
    public Dictionary<int, int> HelperTemporaries { get; } = [];

    private int NoteHelperCall(int token, bool hasVectors = false)
    {
        if (_compiling is not null)
        {
            _compiling.Helpers++;
        }

        HelperTemporaries[token] = hasVectors ? 4 : 2;
        return token;
    }

    /// <summary>
    /// Counts the calls of each function, for <see cref="IsInlinedWithFewLocals"/>, and marks those that are not only called by
    /// name. It is done before any is compiled: what is found then would depend on the order.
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
            MarkAddressTaken(export.Function);
        }

        if (!UsesHostAddresses)
        {
            return;
        }

        foreach (var function in _inliningPositions.Keys)
        {
            foreach (var call in function.Blocks.SelectMany(static block => block.Instructions).OfType<CallInst>())
            {
                if (call.ForMachineCode is { } other)
                {
                    _inlining[_inliningPositions[other]].Facts.IsAddressTaken = true;
                }

                var target = call.Callee switch
                {
                    Function callee => Program.ResolveFunction(callee),
                    GlobalAlias alias => Program.ResolveFunction(alias),
                    _ => null,
                };
                if (target is DefinedFunction defined)
                {
                    var facts = _inlining[_inliningPositions[defined.Function]].Facts;
                    facts.CallSites++;
                    facts.CallsItself |= defined.Function == function;
                    facts.IsAddressTaken |= call.IsMustTail;
                }
            }
        }
    }

    private HashSet<Function>? _recursive;

    /// <summary>
    /// Whether a function may be called again before it has returned: it calls itself, or something that comes to call it. Only calls by name count,
    /// and those through a pointer of which it is known what they call. What any other pointer calls is not known, and that it may be any
    /// function says nothing.
    /// </summary>
    public bool IsRecursive(Function function) => (_recursive ??= FindRecursive()).Contains(function);

    /// <summary>The functions on a way of calls that comes back to where it began: the strongly connected components of the calls (Tarjan's algorithm).</summary>
    private HashSet<Function> FindRecursive()
    {
        var found = new HashSet<Function>(ReferenceEqualityComparer.Instance);
        int count = 0;
        var numbers = new Dictionary<Function, int>(ReferenceEqualityComparer.Instance);
        var lowest = new Dictionary<Function, int>(ReferenceEqualityComparer.Instance);
        var open = new Stack<Function>();
        var isOpen = new HashSet<Function>(ReferenceEqualityComparer.Instance);

        // (A program's functions call one another thousands deep: the way that is being gone is a stack of its own)
        var way = new Stack<(Function Function, IEnumerator<Function> Called)>();
        foreach (var first in _inliningPositions.Keys)
        {
            if (!numbers.ContainsKey(first))
            {
                Enter(first);
            }

            while (way.TryPeek(out var at))
            {
                if (at.Called.MoveNext())
                {
                    var called = at.Called.Current;
                    if (called == at.Function)
                    {
                        found.Add(called);
                    }
                    else if (!numbers.TryGetValue(called, out int number))
                    {
                        Enter(called);
                    }
                    else if (isOpen.Contains(called))
                    {
                        lowest[at.Function] = Math.Min(lowest[at.Function], number);
                    }

                    continue;
                }

                way.Pop();
                if (way.TryPeek(out var caller))
                {
                    lowest[caller.Function] = Math.Min(lowest[caller.Function], lowest[at.Function]);
                }

                if (lowest[at.Function] == numbers[at.Function])
                {
                    // All since it was entered that are still open come back to it
                    bool isAlone = open.Peek() == at.Function;
                    Function member;
                    do
                    {
                        member = open.Pop();
                        isOpen.Remove(member);
                        if (!isAlone)
                        {
                            found.Add(member);
                        }
                    }
                    while (member != at.Function);
                }
            }
        }

        return found;

        void Enter(Function function)
        {
            numbers[function] = lowest[function] = count++;
            open.Push(function);
            isOpen.Add(function);
            way.Push((function, CalledBy(function).GetEnumerator()));
        }

        IEnumerable<Function> CalledBy(Function function)
        {
            foreach (var call in function.Blocks.SelectMany(static block => block.Instructions).OfType<CallInst>())
            {
                if (call.ForMachineCode is { } other)
                {
                    yield return other;
                }

                foreach (var target in CalleesOf(call) ?? [])
                {
                    yield return target.Function;
                }

                var called = call.Callee switch
                {
                    Function callee => Program.ResolveFunction(callee),
                    GlobalAlias alias => Program.ResolveFunction(alias),
                    _ => null,
                };
                if (called is DefinedFunction defined)
                {
                    yield return defined.Function;
                }
            }
        }
    }

    private HashSet<Function>? _referredTo;

    /// <summary>
    /// Whether anything can run a function: something calls it, has its address or makes it known to the host. A library's object
    /// comes with all that is in it, and much of that no program uses.
    /// </summary>
    public bool IsReferredTo(Function function) => (_referredTo ??= FindReferredTo()).Contains(function);

    private HashSet<Function> FindReferredTo()
    {
        var found = new HashSet<Function>(ReferenceEqualityComparer.Instance);
        void Add(FunctionTarget? target)
        {
            if (target is DefinedFunction defined)
            {
                found.Add(defined.Function);
            }
        }

        foreach (var entry in Program.Table)
        {
            Add(entry);
        }

        foreach (var export in Program.FunctionExports)
        {
            Add(export.Target);
        }

        foreach (var call in _inliningPositions.Keys.SelectMany(static function => function.Blocks).SelectMany(static block => block.Instructions).OfType<CallInst>())
        {
            Add(call.Callee switch
            {
                Function callee => Program.ResolveFunction(callee),
                GlobalAlias alias => Program.ResolveFunction(alias),
                _ => null,
            });
            if (call.ForMachineCode is { } other)
            {
                found.Add(other);
            }
        }

        return found;
    }

    /// <summary>
    /// Whether the method of the function that was just compiled, with a local for each value, comes to so many that they keep
    /// the JIT from inlining into it.
    /// </summary>
    private bool HasTooManyLocals(MethodDef method) =>
        method.Body is not null && InliningPlan.OwnLocals(_compiling!, method.LocalCount) > Options.Inlining.RootLocalsNotShared;

    /// <summary>
    /// Whether the function that was just compiled, with a local for each value, may be one that is inlined with locals that
    /// values share, and only with those. It is if its code is short enough then (<see cref="IsOfInlinedSize"/>).
    /// </summary>
    /// <param name="method">The function's method.</param>
    /// <param name="notShared">How many locals fewer it would have.</param>
    private bool IsInlinedWithFewLocals(MethodDef method, int notShared)
    {
        // (code with fewer locals is shorter, by half at the most: the first four are named in one byte, the next in two)
        int locals = method.LocalCount;
        return Options.Inlining.Enabled && _compiling is { IsNever: false, NeedsOwnMethod: false } && method.Body is { } body &&
            locals > InliningPlan.MostOfAnInlinee && locals - notShared <= InliningPlan.MostOfAnInlinee && body.Code.Length / 2 <= MostInlined;
    }

    private bool IsOfInlinedSize(ILBody? body) => body is null || body.Code.Length <= MostInlined;

    /// <summary>The most bytes of CIL that the function being compiled may have for the plan to inline it.</summary>
    private int MostInlined => _compiling is { CallSites: 1, IsAddressTaken: false } ? Options.Inlining.OneCall : Options.Inlining.Small;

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
            // (no warning: there is nothing that a user of a library could do about it)
            _logger.LogInformation(
                "Methods estimated to come to more than {Budget} locals with what is inlined into them, where the JIT may stop inlining: {Count}, the largest '{Name}' with {Locals}",
                _inliningSummary.Budget, _inliningSummary.OverBudget, _inliningSummary.Largest, _inliningSummary.LargestLocals);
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
