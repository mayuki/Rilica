namespace Rilica.Compiler.Tests;

/// <summary>
/// Which functions the JIT is told to inline. It inlines next to none of a program's functions by itself (their
/// CIL is too large for what it takes without being told), and when told to it goes on until a limit of its own
/// stops it: a method it compiles may come to 512 locals, and past that it inlines nothing more there, the
/// runtime's small helpers included. So the plan counts what it asks for.
/// </summary>
public class InliningPlanTests
{
    private readonly List<InliningFunction> _functions = [];

    private InliningFunction Add(string name, int codeSize, int locals = 2, int parameters = 2, int helpers = 0, bool never = false, bool addressTaken = false)
    {
        var function = new InliningFunction
        {
            Name = name,
            CodeSize = codeSize,
            Locals = locals,
            Parameters = parameters,
            Helpers = helpers,
            IsNever = never,
            IsAddressTaken = addressTaken,
        };
        _functions.Add(function);
        return function;
    }

    private void Call(InliningFunction caller, InliningFunction callee, int times = 1)
    {
        for (int i = 0; i < times; i++)
        {
            caller.Calls.Add(_functions.IndexOf(callee));
        }
    }

    private InliningSummary Decide(Action<InliningOptions>? configure = null)
    {
        var options = new InliningOptions();
        configure?.Invoke(options);
        return InliningPlan.Decide(_functions, options);
    }

    [Fact]
    public void WhatHasALargeFrameOnTheThreadsStackIsNotInlined()
    {
        var buffer = Add("buffer", codeSize: 60);
        buffer.FrameSize = 1025;
        var part = Add("part", codeSize: 60);
        part.FrameSize = 600;
        var twoParts = Add("two parts", codeSize: 60);
        twoParts.FrameSize = 8;
        var caller = Add("caller", codeSize: 5000);
        caller.FrameSize = 100_000;
        Call(caller, buffer);
        Call(caller, twoParts);
        Call(twoParts, part, times: 2);

        Decide();

        // One that would bring a large frame only with what it calls is left to the JIT
        Assert.Equal(InliningDecision.Never, buffer.Decision);
        Assert.Equal(InliningDecision.Inline, part.Decision);
        Assert.Equal(InliningDecision.Jit, twoParts.Decision);
    }

    [Fact]
    public void ASmallFunctionIsInlinedWhereverItIsCalled()
    {
        var small = Add("small", codeSize: 100);
        var larger = Add("larger", codeSize: 101);
        var first = Add("first", codeSize: 5000);
        var second = Add("second", codeSize: 5000);
        Call(first, small);
        Call(second, small);
        Call(first, larger);
        Call(second, larger);

        var summary = Decide();

        Assert.Equal(InliningDecision.Inline, small.Decision);
        Assert.Equal(InliningDecision.Jit, larger.Decision);
        Assert.Equal(InliningDecision.Jit, first.Decision);
        Assert.Equal(1, summary.Inlined);
    }

    [Fact]
    public void AFunctionWithOneCallIsInlinedThereUpToASize()
    {
        var once = Add("once", codeSize: 1000);
        var tooLarge = Add("tooLarge", codeSize: 1001);
        var twice = Add("twice", codeSize: 600);
        var pointed = Add("pointed", codeSize: 600, addressTaken: true);
        var caller = Add("caller", codeSize: 5000);
        var other = Add("other", codeSize: 5000);
        Call(caller, once);
        Call(caller, tooLarge);
        Call(caller, twice);
        Call(other, twice);
        Call(caller, pointed);

        Decide();

        Assert.Equal(InliningDecision.Inline, once.Decision);
        Assert.Equal(InliningDecision.Jit, tooLarge.Decision);
        // Two calls are two copies of it; and one whose address is taken has a copy of its own besides
        Assert.Equal(InliningDecision.Jit, twice.Decision);
        Assert.Equal(InliningDecision.Jit, pointed.Decision);
    }

    [Fact]
    public void WhatTheProgramSaysNotToInlineIsNeverInlined()
    {
        var never = Add("never", codeSize: 10, never: true);
        var caller = Add("caller", codeSize: 5000);
        Call(caller, never);

        var summary = Decide();

        // (the JIT would inline one this small by itself)
        Assert.Equal(InliningDecision.Never, never.Decision);
        Assert.Equal(1, summary.Never);
    }

    [Fact]
    public void WhatTheJitCannotInlineIsNotAskedFor()
    {
        var manyLocals = Add("manyLocals", codeSize: 90, locals: 33);
        var manyParameters = Add("manyParameters", codeSize: 90, parameters: 33);
        var fits = Add("fits", codeSize: 90, locals: 32, parameters: 32);
        var caller = Add("caller", codeSize: 5000);
        Call(caller, manyLocals, 2);
        Call(caller, manyParameters, 2);
        Call(caller, fits, 2);

        Decide();

        Assert.Equal(InliningDecision.Jit, manyLocals.Decision);
        Assert.Equal(InliningDecision.Jit, manyParameters.Decision);
        Assert.Equal(InliningDecision.Inline, fits.Decision);
    }

    [Fact]
    public void WhatIsInlinedIntoAFunctionCountsToItsSize()
    {
        var leaf = Add("leaf", codeSize: 60);
        var three = Add("three", codeSize: 60);
        var five = Add("five", codeSize: 60);
        var caller = Add("caller", codeSize: 5000);
        Call(three, leaf, 3);
        Call(five, leaf, 5);
        Call(caller, three, 2);
        Call(caller, five, 2);

        Decide();

        // 60 and three times 60 are 240, within the 300 that a small function may come to; with five they are 360
        Assert.Equal(InliningDecision.Inline, leaf.Decision);
        Assert.Equal(InliningDecision.Inline, three.Decision);
        Assert.Equal(InliningDecision.Jit, five.Decision);
    }

    [Fact]
    public void AFunctionThatCallsItselfIsNotInlined()
    {
        var self = Add("self", codeSize: 40);
        var ping = Add("ping", codeSize: 40);
        var pong = Add("pong", codeSize: 40);
        var caller = Add("caller", codeSize: 5000);
        Call(self, self);
        Call(ping, pong);
        Call(pong, ping);
        Call(caller, self, 2);
        Call(caller, ping, 2);
        Call(caller, pong, 2);

        Decide();

        Assert.Equal(InliningDecision.Jit, self.Decision);
        // (one of two that call each other is inlined into the other, and that is where it ends)
        Assert.Contains(InliningDecision.Jit, (InliningDecision[])[ping.Decision, pong.Decision]);
    }

    [Fact]
    public void AMethodIsKeptUnderTheLocalsTheJitInlinesUpTo()
    {
        // What the JIT is estimated to add to a method's locals: 3 for a helper it inlines, and four tenths of a
        // function's own locals and parameters
        var large = Add("large", codeSize: 800, locals: 10, parameters: 5, helpers: 60);
        var medium = Add("medium", codeSize: 800, locals: 10, parameters: 5, helpers: 40);
        var little = Add("little", codeSize: 800, locals: 10, parameters: 5, helpers: 10);
        var small = Add("small", codeSize: 50, locals: 3, parameters: 2);
        var caller = Add("caller", codeSize: 5000, locals: 20, parameters: 5, helpers: 5);
        var other = Add("other", codeSize: 5000);
        Call(caller, large);
        Call(caller, medium);
        Call(caller, little);
        Call(caller, small, 2);
        Call(other, small);

        // 25 + 15 of the caller's own, 186 + 126 + 36 of the three, 2 and 2 of the small one: 392
        var summary = Decide();
        Assert.All((InliningFunction[])[large, medium, little, small], function => Assert.Equal(InliningDecision.Inline, function.Decision));
        Assert.Equal(0, summary.KeptOut);

        // With less to spend, the one that takes most is left out first, and no more than it takes
        summary = Decide(options => options.RootLocals = 250);
        Assert.Equal(InliningDecision.Jit, large.Decision);
        Assert.Equal(InliningDecision.Inline, medium.Decision);
        Assert.Equal(InliningDecision.Inline, little.Decision);
        Assert.Equal(1, summary.KeptOut);
        Assert.Equal(0, summary.OverBudget);

        // A small function that is called from elsewhere too is not given up for one caller: that method stays over
        var many = Add("many", codeSize: 5000);
        Call(many, small, 30);
        summary = Decide(options => options.RootLocals = 50);
        Assert.All((InliningFunction[])[large, medium, little], function => Assert.Equal(InliningDecision.Jit, function.Decision));
        Assert.Equal(InliningDecision.Inline, small.Decision);
        Assert.Equal(3, summary.KeptOut);
        Assert.Equal(1, summary.OverBudget);
        Assert.Equal("many", summary.Largest);
    }

    [Fact]
    public void AMethodWithLocalsNotSharedMayHaveMoreButNothingIsInlinedForIt()
    {
        var once = Add("once", codeSize: 800, locals: 10, parameters: 5);
        var small = Add("small", codeSize: 50, locals: 3, parameters: 2);
        var caller = Add("caller", codeSize: 5000, locals: 430, parameters: 5);
        var other = Add("other", codeSize: 5000);
        Call(caller, once);
        Call(caller, small);
        Call(other, small);

        // It is past what a method is kept under, so the function that is called here alone is left out of it either way
        var summary = Decide();
        Assert.Equal(InliningDecision.Jit, once.Decision);
        Assert.Equal(InliningDecision.Inline, small.Decision);
        Assert.Equal((1, 1), (summary.KeptOut, summary.OverBudget));

        caller.HasLocalsNotShared = true;
        summary = Decide();
        Assert.Equal(InliningDecision.Jit, once.Decision);
        Assert.Equal((1, 0), (summary.KeptOut, summary.OverBudget));

        summary = Decide(static options => options.RootLocalsNotShared = 430);
        Assert.Equal((1, 1, 430), (summary.KeptOut, summary.OverBudget, summary.Budget));

        // What is said of several is true of each
        var another = Add("another", codeSize: 5000, locals: 410, parameters: 5);
        Call(another, small);
        summary = Decide(static options => options.RootLocalsNotShared = 430);
        Assert.Equal((2, 400), (summary.OverBudget, summary.Budget));
    }

    [Fact]
    public void NothingIsDecidedWhenInliningIsOff()
    {
        var small = Add("small", codeSize: 50);
        var never = Add("never", codeSize: 50, never: true);
        var own = Add("own", codeSize: 50);
        own.NeedsOwnMethod = true;
        var caller = Add("caller", codeSize: 5000);
        Call(caller, small, 2);
        Call(caller, never);
        Call(caller, own);

        var summary = Decide(options => options.Enabled = false);

        Assert.Equal(InliningDecision.Jit, small.Decision);
        Assert.Equal(InliningDecision.Jit, never.Decision);

        // (not a matter of speed)
        Assert.Equal(InliningDecision.Never, own.Decision);
        Assert.Equal(default, summary);
    }
}
