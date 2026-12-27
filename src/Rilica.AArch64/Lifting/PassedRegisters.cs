using Rilica.IR;

namespace Rilica.AArch64.Lifting;

/// <summary>A call by a function in machine code of another, and what the two hand each other in the block of registers.</summary>
/// <param name="Passed">What is written for the call, by the registers.</param>
/// <param name="Read">What is read after it.</param>
internal sealed record CallWithRegisters(Function Callee, List<(int Register, Instruction Store)> Passed, List<(int Register, Instruction Value)> Read);

/// <summary>
/// Takes out of the functions in machine code what they hand each other in registers and nobody asks for, once all of them
/// are there.
/// </summary>
/// <remarks>
/// A function is translated before those that call it, so it writes every register that it changes when it returns: those
/// that it computed with, and the flags, which take several instructions. Its callers read what they go on with, and that
/// is mostly little. What is left out may be all that another value was computed for, and so on through the calls, in both
/// directions.
/// </remarks>
internal sealed class PassedRegisters
{
    /// <summary>What a function hands to its callers and those that it calls.</summary>
    /// <param name="Taken">What it reads from the block when it begins.</param>
    /// <param name="Given">What it writes there when it returns.</param>
    private sealed record Exchange(List<(int Register, Instruction Value)> Taken, List<(int Register, Instruction Store)> Given, List<CallWithRegisters> Calls);

    private readonly Dictionary<Function, Exchange> _exchanges = new(ReferenceEqualityComparer.Instance);
    private readonly HashSet<Instruction> _gone = new(ReferenceEqualityComparer.Instance);

    /// <summary>Takes note of a function. What is told of it may have been taken out of it already.</summary>
    public void Add(Function function, IEnumerable<(int Register, Instruction Value)> taken, IEnumerable<(int Register, Instruction Store)> given, IEnumerable<CallWithRegisters> calls)
    {
        var there = function.Blocks.SelectMany(static block => block.Instructions).ToHashSet<Instruction>(ReferenceEqualityComparer.Instance);
        _exchanges.Add(function, new Exchange(ThoseIn(taken), ThoseIn(given), [.. calls.Select(call => call with { Passed = ThoseIn(call.Passed), Read = ThoseIn(call.Read) })]));

        List<(int, Instruction)> ThoseIn(IEnumerable<(int, Instruction Instruction)> parts) => [.. parts.Where(part => there.Contains(part.Instruction))];
    }

    /// <param name="functions">All functions of the program.</param>
    /// <param name="calledByAny">Those that something else calls as well, of which nobody knows what it reads.</param>
    public void DropUnread(IEnumerable<Function> functions, IEnumerable<Function> calledByAny)
    {
        var callers = new Dictionary<Function, List<(Function Caller, CallWithRegisters Call)>>(ReferenceEqualityComparer.Instance);
        var pending = new Stack<Function>(functions.Where(_exchanges.ContainsKey));
        var isPending = pending.ToHashSet<Function>(ReferenceEqualityComparer.Instance);
        foreach (var caller in pending)
        {
            foreach (var call in _exchanges[caller].Calls)
            {
                if (!callers.TryGetValue(call.Callee, out var ofIt))
                {
                    callers.Add(call.Callee, ofIt = []);
                }

                ofIt.Add((caller, call));
            }
        }

        var known = isPending.Except(calledByAny, ReferenceEqualityComparer.Instance).ToHashSet(ReferenceEqualityComparer.Instance);
        while (pending.TryPop(out var function))
        {
            isPending.Remove(function);
            var (_, given, calls) = _exchanges[function];
            var unread = new HashSet<Instruction>(ReferenceEqualityComparer.Instance);
            if (known.Contains(function) && callers.TryGetValue(function, out var by))
            {
                var read = by.SelectMany(static caller => caller.Call.Read).Where(IsThere).Select(static read => read.Register).ToHashSet();
                unread.UnionWith(given.Where(IsThere).Where(given => !read.Contains(given.Register)).Select(static given => given.Store));
            }

            foreach (var call in calls)
            {
                if (_exchanges.TryGetValue(call.Callee, out var callee))
                {
                    var taken = callee.Taken.Where(IsThere).Select(static taken => taken.Register).ToHashSet();
                    unread.UnionWith(call.Passed.Where(IsThere).Where(passed => !taken.Contains(passed.Register)).Select(static passed => passed.Store));
                }
            }

            if (unread.Count == 0)
            {
                continue;
            }

            // (fewer may be asked for now of those that it calls, and fewer given by those that call it)
            _gone.UnionWith(UnusedInstructions.Drop(function, unread));
            foreach (var other in calls.Select(static call => call.Callee).Concat(callers.GetValueOrDefault(function, []).Select(static caller => caller.Caller)))
            {
                if (_exchanges.ContainsKey(other) && isPending.Add(other))
                {
                    pending.Push(other);
                }
            }
        }
    }

    private bool IsThere((int Register, Instruction Instruction) part) => !_gone.Contains(part.Instruction);
}
