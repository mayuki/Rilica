namespace Rilica.Compiler;

/// <summary>Which functions the JIT is told to inline where they are called, and which not to.</summary>
/// <remarks>
/// The JIT inlines next to none of a program's functions by itself: it takes a method of up to 100 bytes of CIL
/// that its estimate finds worth it, and an access of memory is a dozen bytes here. A method that says so
/// (<c>AggressiveInlining</c>) it inlines whatever the size, until one of its own limits stops it; those are what
/// the sizes here keep away from.
/// </remarks>
public sealed class InliningOptions
{
    /// <summary>False leaves every method as it is: the JIT chooses.</summary>
    public bool Enabled { get; set; } = true;

    /// <summary>The most bytes of CIL of a function that is inlined wherever it is called.</summary>
    public int Small { get; set; } = 100;

    /// <summary>The most a small function comes to with what is inlined into it.</summary>
    public int SmallExpanded { get; set; } = 300;

    /// <summary>The most bytes of CIL of a function that is inlined where its one call is.</summary>
    public int OneCall { get; set; } = 1000;

    /// <summary>The most a function with one call comes to with what is inlined into it.</summary>
    public int OneCallExpanded { get; set; } = 3000;

    /// <summary>
    /// The most bytes of a frame on the thread's stack that a function has, with what is inlined into it, and is still
    /// inlined itself. A caller has the frame for as long as it runs: one that calls itself would use up the stack
    /// with buffers that are in use for a moment.
    /// </summary>
    public int Frame { get; set; } = 1024;

    /// <summary>
    /// The most locals a method is estimated to come to in the JIT with what is inlined into it. The JIT inlines
    /// nothing more into a method that has nine tenths of the 1,024 locals it tracks, its own temporaries and
    /// the runtime's helpers included, which was at 540 to 600 by the estimate, so this stays well under it.
    /// </summary>
    public int RootLocals { get; set; } = 400;

    /// <summary>
    /// The same of a method in which each value has a local of its own, as with addresses of the host. A function that comes
    /// to more by itself has locals that values share instead. It is closer to where the JIT stops, which leaves less room
    /// for what else is inlined, but on an Apple M4 what shared locals cost is more than that.
    /// </summary>
    public int RootLocalsNotShared { get; set; } = 800;
}

/// <summary>What is decided for a function.</summary>
internal enum InliningDecision
{
    /// <summary>Nothing: the JIT chooses.</summary>
    Jit,

    /// <summary>The JIT is told to inline it wherever it is called.</summary>
    Inline,

    /// <summary>The JIT is told not to inline it.</summary>
    Never,
}

/// <summary>What the plan knows of a function, and what it decides for it.</summary>
internal sealed class InliningFunction
{
    public required string Name { get; init; }

    /// <summary>The bytes of CIL of its method.</summary>
    public int CodeSize { get; set; }

    /// <summary>The locals and the parameters of its method.</summary>
    public int Locals { get; set; }

    public int Parameters { get; set; }

    /// <summary>The calls in it that the JIT inlines whatever is decided here: the runtime's helpers, an import's method.</summary>
    public int Helpers { get; set; }

    /// <summary>
    /// The bytes its frame has on the stack of the thread, where it is there (0 elsewhere): what a method has more of
    /// with this one inlined into it, for as long as it runs.
    /// </summary>
    public long FrameSize { get; set; }

    /// <summary>The functions it calls by name, by their positions: one for each call, in the order of the code.</summary>
    public List<int> Calls { get; } = [];

    /// <summary>
    /// The program says not to inline it (<c>noinline</c>), or that it seldom runs (<c>cold</c>), or it makes a tail call,
    /// for which the JIT does not.
    /// </summary>
    public bool IsNever { get; set; }

    /// <summary>
    /// Its code is only right in a method of its own: it goes by the place of its frame, or a jump goes back to it. Its
    /// method says so even where the rest is left to the JIT.
    /// </summary>
    public bool NeedsOwnMethod { get; set; }

    /// <summary>It is called through a pointer, by the host or by a tail call as well: there is a copy of it that is not inlined.</summary>
    public bool IsAddressTaken { get; set; }

    /// <summary>
    /// How many calls of it by name the program has before its functions are compiled, where that is asked for
    /// (<see cref="Calls"/> has them all only afterwards).
    /// </summary>
    public int CallSites { get; set; }

    /// <summary>
    /// It has a call of itself by name (told where <see cref="CallSites"/> is). Its frame is on the stack many times, and before
    /// the JIT optimizes it each local has a place there.
    /// </summary>
    public bool CallsItself { get; set; }

    /// <summary>Each of its values has a local of its own.</summary>
    public bool HasLocalsNotShared { get; set; }

    public InliningDecision Decision { get; set; }
}

/// <summary>What a plan came to.</summary>
/// <param name="Inlined">The functions the JIT is told to inline.</param>
/// <param name="Never">The functions it is told not to.</param>
/// <param name="KeptOut">The functions with one call that are not inlined for the locals of their caller.</param>
/// <param name="OverBudget">The methods that are estimated to come to more locals than the options allow all the same.</param>
/// <param name="Budget">What the options allow them, the least of it where that is not the same for all.</param>
/// <param name="Largest">The method with the largest estimate among those, and that estimate.</param>
internal readonly record struct InliningSummary(int Inlined, int Never, int KeptOut, int OverBudget, int Budget, string? Largest, int LargestLocals);

/// <summary>
/// Decides what the JIT is told about each function of a program.
/// <list type="bullet">
/// <item>Never inlined: what the program says not to inline, or says seldom runs. The JIT would inline the smallest
/// of them by itself, and what it inlines counts against what else it can. So is a function with a large frame on the
/// thread's stack, which its caller would have all the time.</item>
/// <item>Inlined wherever it is called: a small function, as long as it stays small with what is inlined into
/// it.</item>
/// <item>Inlined where its one call is: a function of up to a larger size that nothing else calls or points to. No
/// second copy of it is made by that.</item>
/// </list>
/// A function that calls itself, directly or through others, is left to the JIT, and so is one that the JIT cannot
/// inline: with more than 32 locals or 32 parameters.
/// </summary>
/// <remarks>
/// The limit that matters is the JIT's count of locals in the method it compiles: a method inlined into it adds
/// its locals and temporaries for its arguments, and at nine tenths of the 1,024 locals that the JIT tracks it
/// inlines nothing more there, not even the runtime's helper that is a conditional move. The time it allows itself for inlining ("inline exceeds budget")
/// was never what stopped it in a kernel, the locals were. What a method comes to is estimated as it was measured
/// with the JIT's events: its own locals and parameters, 3 for a helper it inlines, and four tenths of the locals
/// and parameters of each function inlined (the JIT stopped at 540 to 600 by this estimate). Where a method would
/// come to more than <see cref="InliningOptions.RootLocals"/>, the functions with one call that take most are left
/// out of it. A small function with several callers is not given up for one of them; a method that stays over is
/// counted in the summary (one with locals that values do not share where it is over <see cref="InliningOptions.RootLocalsNotShared"/>).
/// </remarks>
internal static class InliningPlan
{
    /// <summary>The most locals, and the most parameters, of a method that the JIT inlines.</summary>
    public const int MostOfAnInlinee = 32;

    private const int PerHelper = 3;

    /// <summary>What a function's method, with so many locals, is estimated to come to by itself, without functions inlined into it.</summary>
    public static int OwnLocals(InliningFunction function, int locals) => locals + function.Parameters + (PerHelper * function.Helpers);

    public static InliningSummary Decide(IReadOnlyList<InliningFunction> functions, InliningOptions options)
    {
        foreach (var function in functions)
        {
            function.Decision = function.NeedsOwnMethod ? InliningDecision.Never : InliningDecision.Jit;
        }

        if (!options.Enabled)
        {
            return default;
        }

        int count = functions.Count;
        int[] sites = new int[count];
        foreach (var function in functions)
        {
            foreach (int callee in function.Calls)
            {
                sites[callee]++;
            }
        }

        // What a function adds to the locals of the method it is inlined into, and what it comes to in CIL, both
        // with what is inlined into it
        int[] cost = new int[count];
        long[] expanded = new long[count], frame = new long[count];
        byte[] state = new byte[count];
        bool[] cyclic = new bool[count];
        int keptOut = 0, overBudget = 0, budget = 0, largestLocals = 0;
        string? largest = null;
        const byte InProgress = 1, Done = 2;

        void Finish(int index)
        {
            var function = functions[index];
            int own = function.Locals + function.Parameters;
            int estimate = OwnLocals(function, function.Locals);
            long size = function.CodeSize;
            frame[index] = function.FrameSize;
            foreach (int callee in function.Calls)
            {
                if (functions[callee].Decision == InliningDecision.Inline)
                {
                    estimate += cost[callee];
                    size += expanded[callee];
                    frame[index] += frame[callee];
                }
            }

            if (estimate > options.RootLocals)
            {
                // The functions called only here, the one that takes most first: leaving one out changes nothing
                // anywhere else
                var onlyHere = new List<int>();
                foreach (int callee in function.Calls)
                {
                    if (functions[callee].Decision == InliningDecision.Inline && sites[callee] == 1)
                    {
                        onlyHere.Add(callee);
                    }
                }

                onlyHere.Sort((a, b) => cost[a] != cost[b] ? cost[b].CompareTo(cost[a]) : a.CompareTo(b));
                foreach (int callee in onlyHere)
                {
                    functions[callee].Decision = InliningDecision.Jit;
                    estimate -= cost[callee];
                    size -= expanded[callee];
                    frame[index] -= frame[callee];
                    keptOut++;
                    if (estimate <= options.RootLocals)
                    {
                        break;
                    }
                }
            }

            int inlined = estimate - own - (PerHelper * function.Helpers);
            int allowed = function.HasLocalsNotShared ? options.RootLocalsNotShared : options.RootLocals;
            if (estimate > allowed && inlined > 0)
            {
                budget = overBudget++ == 0 ? allowed : Math.Min(budget, allowed);
                if (estimate > largestLocals)
                {
                    (largest, largestLocals) = (function.Name, estimate);
                }
            }

            cost[index] = (((2 * own) + 4) / 5) + (PerHelper * function.Helpers) + inlined;
            expanded[index] = size;

            if (function.IsNever || function.NeedsOwnMethod || function.FrameSize > options.Frame)
            {
                function.Decision = InliningDecision.Never;
            }
            else if (sites[index] > 0 && !cyclic[index] && frame[index] <= options.Frame && function.Locals <= MostOfAnInlinee && function.Parameters <= MostOfAnInlinee)
            {
                bool small = function.CodeSize <= options.Small && size <= options.SmallExpanded;
                bool oneCall = sites[index] == 1 && !function.IsAddressTaken && function.CodeSize <= options.OneCall && size <= options.OneCallExpanded;
                if (small || oneCall)
                {
                    function.Decision = InliningDecision.Inline;
                }
            }
        }

        // The callees first. A function met again while its callees are looked at calls itself through them
        var stack = new Stack<(int Function, int Next)>();
        for (int root = 0; root < count; root++)
        {
            if (state[root] != 0)
            {
                continue;
            }

            state[root] = InProgress;
            stack.Push((root, 0));
            while (stack.Count > 0)
            {
                var (index, next) = stack.Pop();
                var calls = functions[index].Calls;
                while (next < calls.Count && state[calls[next]] != 0)
                {
                    if (state[calls[next]] == InProgress)
                    {
                        cyclic[calls[next]] = true;
                    }

                    next++;
                }

                if (next < calls.Count)
                {
                    stack.Push((index, next + 1));
                    state[calls[next]] = InProgress;
                    stack.Push((calls[next], 0));
                }
                else
                {
                    Finish(index);
                    state[index] = Done;
                }
            }
        }

        int inlinedCount = 0, never = 0;
        foreach (var function in functions)
        {
            inlinedCount += function.Decision == InliningDecision.Inline ? 1 : 0;
            never += function.Decision == InliningDecision.Never ? 1 : 0;
        }

        return new InliningSummary(inlinedCount, never, keptOut, overBudget, budget, largest, largestLocals);
    }
}
