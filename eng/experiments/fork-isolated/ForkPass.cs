using Rilica.IR;

// A direct-call, single input module experiment. The IR exposed by Rilica is
// mutable before linking. No patched compiler or IL postprocessor is needed.
sealed class ForkPass(Module module)
{
    static readonly IntType I32 = new() { Bits = 32, Size = 4, StoreSize = 4, Align = 4 };
    static readonly IntType I64 = new() { Bits = 64, Size = 8, StoreSize = 8, Align = 8 };
    static readonly VoidType Void = new();
    readonly PointerType ptr = module.PointerType;
    readonly bool legacy = Environment.GetEnvironmentVariable("FORKLAB_PASS") == "legacy";
    readonly GlobalVariable replay = new()
    {
        Name = "poc_replaying", Type = module.PointerType, ValueType = I32, Align = 4, Linkage = Linkage.External
    };
    readonly Dictionary<string, Function> helpers = new();
    static ConstantInt Num(int v) => new() { Type = I32, Value = (uint)v };
    static BasicBlock Block() => new() { Type = new LabelType() };
    static T Emit<T>(BasicBlock b, T i) where T : Instruction
    {
        i.Parent = b;
        b.Instructions.Add(i);
        return i;
    }

    Function Import(string name, IRType result, params IRType[] args)
    {
        if (helpers.TryGetValue(name, out var found)) return found;
        if (module.Functions.Any(f => f.Name == name)) throw new InvalidDataException(name);
        var fn = new Function
        {
            Name = name,
            Type = ptr,
            Linkage = Linkage.External,
            FunctionType = new FunctionType { Return = result, Params = args },
            Arguments = args.Select((t, i) => new Argument { Type = t, Index = i }).ToArray()
        };
        module.Add(fn);
        return helpers[name] = fn;
    }

    static CallInst Call(Function f, params Value[] args) => new()
    {
        Op = Opcode.Call,
        Type = f.FunctionType.Return,
        Callee = f,
        FunctionType = f.FunctionType,
        Operands = args
    };

    static IEnumerable<CallInst> Calls(Function f) =>
        f.Blocks.SelectMany(b => b.Instructions).OfType<CallInst>();

    // A fork-capable pthread start routine is a second replay root. The
    // trampoline captures its argument and guest SP after musl starts the
    // thread. The export calls the original (possibly internal) callback.
    Function WorkerEntry(Function routine, int id)
    {
        if (legacy || routine.Arguments is not [{ Type: PointerType }] ||
            routine.FunctionType.Return is not PointerType)
            throw new NotSupportedException("expected void *worker(void *) with guest replay");
        Function Wrapper(string name, Function target, bool passId)
        {
            var wrapper = Import(name, ptr, ptr);
            var block = wrapper.AddBlock(Block());
            var result = Emit(block, passId ? Call(target, Num(id), wrapper.Arguments[0])
                                            : Call(target, wrapper.Arguments[0]));
            Emit(block, new Instruction { Type = Void, Op = Opcode.Ret, Operands = [result] });
            return wrapper;
        }
        Wrapper($"poc_worker_{id}", routine, false);
        return Wrapper($"poc_start_{id}", Import("poc_invoke_worker", ptr, I32, ptr), true);
    }

    // Poll back edges only in the application module of a threaded build.
    // Pure computation then cooperates even when it makes no system calls.
    void PollLoops(Function[] functions)
    {
        var poll = Import("poc_poll", Void);
        foreach (var block in functions.SelectMany(f => f.Blocks))
        {
            bool back = block.Terminator switch
            {
                BranchInst br => br.TrueTarget.Index <= block.Index || br.FalseTarget?.Index <= block.Index,
                SwitchInst sw => sw.DefaultTarget.Index <= block.Index || sw.Cases.Any(c => c.Target.Index <= block.Index),
                IndirectBrInst jump => jump.Destinations.Any(t => t.Index <= block.Index),
                _ => false
            };
            if (!back) continue;
            var check = Call(poll);
            check.Parent = block;
            block.Instructions.Insert(block.Instructions.Count - 1, check);
        }
    }

    public int Run(Function main)
    {
        if (!legacy) module.Add(replay);
        var definitions = module.Functions.Where(f => !f.IsDeclaration).ToArray();
        var fork = module.Functions.SingleOrDefault(f => f.IsDeclaration && f.Name == "poc_clone")
            ?? throw new NotSupportedException("No fork declaration in input");
        if (fork.FunctionType.Return is not IntType { Bits: 64 } || fork.FunctionType.Params.Length != 0)
            throw new NotSupportedException("Expected long poc_clone(void)");
        // PG mode audits just the direct startup path. The rest of the
        // postmaster, callbacks, and signals are outside this experiment.
        if (Environment.GetEnvironmentVariable("FORKLAB_PG") == "1")
            definitions = definitions.Where(f => f.Name is "poc_app" or "PostmasterMain" or "StartChildProcess"
                or "fork_process" or "fork" or "_Fork").ToArray();
        bool roots = Environment.GetEnvironmentVariable("FORKLAB_PG") == "roots";
        if (roots)
            definitions = definitions.Where(f => f.Name is "poc_aux" or "poc_conn"
                or "fork_process" or "fork" or "_Fork").ToArray();
        bool valkey = Environment.GetEnvironmentVariable("FORKLAB_VALKEY") == "1";
        if (valkey)
            definitions = definitions.Where(f => f.Name is "poc_rdb" or "serverFork" or "fork" or "_Fork").ToArray();
        var targets = new HashSet<Function> { fork };
        foreach (var f in definitions)
            foreach (var c in Calls(f))
                if (c.Callee is not (Function or GlobalAlias))
                    throw new NotSupportedException($"indirect call or inline asm in {f.Name}");
        bool more;
        do
        {
            more = false;
            foreach (var f in definitions)
                if (Calls(f).Any(c => c.Callee is Function callee && targets.Contains(callee))) more |= targets.Add(f);
        } while (more);
        Dictionary<Function, Function> workers = [];
        var starts = definitions.SelectMany(Calls)
            .Where(c => c.Callee is Function { Name: "pthread_create" }).ToArray();
        foreach (var start in starts)
        {
            if (start.Operands is not [_, _, Function routine, _] || !targets.Contains(routine)) continue;
            if (!workers.TryGetValue(routine, out var trampoline))
                workers[routine] = trampoline = WorkerEntry(routine, workers.Count);
            start.Operands[2] = trampoline;
        }
        if (starts.Length != 0 && Environment.GetEnvironmentVariable("FORKLAB_POLLS") != "0")
            PollLoops(definitions);
        // Calls made through a library callback could hide an unrecorded
        // frame. This prototype accepts only direct paths inside the app.
        foreach (var f in definitions)
            foreach (var op in f.Blocks.SelectMany(b => b.Instructions).SelectMany(i => i.Operands))
                if (op is Function passed && targets.Contains(passed))
                    throw new NotSupportedException("fork-capable callback");
        if (roots && targets.Count(f => f.Name is "poc_aux" or "poc_conn") != 2)
            throw new NotSupportedException("missing PG entry point");
        if (valkey && !targets.Any(f => f.Name == "poc_rdb")) throw new NotSupportedException("missing Valkey RDB entry");
        if (!roots && !valkey && workers.Count == 0 && !targets.Contains(main)) throw new NotSupportedException("No direct path from main to fork");
        int id = 0;
        foreach (var f in definitions.Where(targets.Contains))
        {
            var calls = Calls(f).Where(c => c.Callee is Function callee && targets.Contains(callee)).ToArray();
            Rewrite(f, ++id, calls);
        }
        Console.Error.WriteLine($"rewritten={id}/{definitions.Length} application functions");
        return workers.Count;
    }

    AllocaInst Slot(IRType type) => new()
    {
        Op = Opcode.Alloca,
        Type = ptr,
        AllocatedType = type,
        Align = type.Align,
        Operands = [new ConstantInt { Type = I64, Value = 1 }]
    };

    static StoreInst Save(AllocaInst slot, Value value) => new()
    {
        Op = Opcode.Store,
        Type = Void,
        Align = slot.Align,
        IsVolatile = true,
        Operands = [value, slot]
    };

    // Split BEFORE a resumable call. The copying process resumes at the
    // call itself, reconstructing the next frame or getting 0 at the leaf.
    static BasicBlock Split(Function f, CallInst c)
    {
        var b = c.Parent;
        var next = f.InsertBlock(b.Index + 1, Block());
        var code = b.Instructions;
        int at = code.IndexOf(c);
        for (int i = at; i < code.Count; ++i) Emit(next, code[i]);
        code.RemoveRange(at, code.Count - at);
        foreach (var block in f.Blocks)
            foreach (var phi in block.Instructions.OfType<PhiInst>())
                for (int k = 0; k < phi.IncomingBlocks.Length; k++)
                    if (phi.IncomingBlocks[k] == b) phi.IncomingBlocks[k] = next;
        return next;
    }

    void Rewrite(Function f, int id, CallInst[] calls)
    {
        if (f.FunctionType.IsVarArg || f.Arguments.Any(a => a.Attributes.ByValType != null)
            || calls.Any(c => c.IsMustTail || c.ArgumentAttributes.Any(a => a.ByValType != null)))
            throw new NotSupportedException("Variadic or by-value frame");
        var entry = f.Blocks[0];
        var dispatch = f.InsertBlock(0, Block());
        foreach (var a in f.Blocks.SelectMany(b => b.Instructions).OfType<AllocaInst>().ToArray())
        {
            if (a.Parent != entry || a.Operands is not [ConstantInt])
                throw new NotSupportedException("Non-static alloca");
            entry.Instructions.Remove(a);
            Emit(dispatch, a);
        }
        var pc = Emit(dispatch, Slot(I32));
        var marker = legacy ? null : Emit(dispatch, Slot(I32));
        var cases = new List<(ConstantInt, BasicBlock)>();
        foreach (var call in calls)
        {
            var before = call.Parent;
            var resume = Split(f, call);
            var site = Num(cases.Count + 1);
            cases.Add((site, resume));
            Emit(before, Save(pc, site));
            if (marker != null) Emit(before, Save(marker, Num(id)));
            Emit(before, new BranchInst { Op = Opcode.Br, Type = Void, TrueTarget = resume });
        }

        // A use needs a slot only when a new resume edge can reach it
        // without going through the block defining its value.
        Dictionary<BasicBlock, HashSet<BasicBlock>> bypass = new();
        bool NeedsSlot(BasicBlock def, BasicBlock use)
        {
            if (legacy) return true;
            if (!bypass.TryGetValue(def, out var reached))
            {
                reached = bypass[def] = new();
                Stack<BasicBlock> todo = new(cases.Select(c => c.Item2));
                while (todo.TryPop(out var block))
                {
                    if (block == def || !reached.Add(block)) continue;
                    switch (block.Terminator)
                    {
                        case BranchInst br:
                            todo.Push(br.TrueTarget);
                            if (br.FalseTarget != null) todo.Push(br.FalseTarget);
                            break;
                        case SwitchInst sw:
                            todo.Push(sw.DefaultTarget);
                            foreach (var c in sw.Cases) todo.Push(c.Target);
                            break;
                        case IndirectBrInst indirect:
                            foreach (var dest in indirect.Destinations) todo.Push(dest);
                            break;
                        case { Op: Opcode.Ret or Opcode.Unreachable }:
                            break;
                        default: throw new NotSupportedException("unexpected terminator");
                    }
                }
            }
            return reached.Contains(use);
        }

        // A phi's operands are used on predecessor edges, before their terminator.
        // The fixed slots are in guest memory, cloned with the guest's C stack.
        Dictionary<Instruction, AllocaInst> slots = new();
        var original = f.Blocks.Skip(1).SelectMany(b => b.Instructions).ToArray();
        foreach (var user in original)
        {
            for (int k = 0; k < user.Operands.Length; k++)
            {
                if (user.Operands[k] is not Instruction def || def is AllocaInst) continue;
                var at = user is PhiInst phi ? phi.IncomingBlocks[k].Terminator : user;
                if (def.Parent == at.Parent || !NeedsSlot(def.Parent, at.Parent)) continue;
                if (def.Type is not (IntType or PointerType or FloatType))
                    throw new NotSupportedException($"non-scalar value {def.Type}");
                if (!slots.TryGetValue(def, out var slot))
                    slots[def] = slot = Emit(dispatch, Slot(def.Type));
                var load = new LoadInst
                {
                    Type = def.Type,
                    Op = Opcode.Load,
                    IsVolatile = true,
                    Parent = at.Parent,
                    Align = slot.Align,
                    Operands = [slot]
                };
                var list = at.Parent.Instructions;
                list.Insert(list.IndexOf(at), load);
                user.Operands[k] = load;
            }
            if (legacy && user.Op == Opcode.Ret)
            {
                var leave = Call(Import("poc_leave", Void));
                leave.Parent = user.Parent;
                var list = user.Parent.Instructions;
                list.Insert(list.IndexOf(user), leave);
            }
        }
        foreach (var (def, slot) in slots)
        {
            var save = Save(slot, def);
            save.Parent = def.Parent;
            var list = def.Parent.Instructions;
            int at = def is PhiInst ? list.FindIndex(i => i is not PhiInst) : list.IndexOf(def) + 1;
            list.Insert(at, save);
        }
        // Only the child needs to cross into the managed host. The normal
        // path checks one word and records its site in the guest frame.
        if (!legacy)
        {
            var flag = Emit(dispatch, new LoadInst
            {
                Op = Opcode.Load, Type = I32, IsVolatile = true, Align = 4, Operands = [replay]
            });
            var cold = f.InsertBlock(1, Block());
            Emit(dispatch, new SwitchInst
            {
                Type = Void, Op = Opcode.Switch, Operands = [flag],
                DefaultTarget = entry, Cases = [(Num(1), cold)]
            });
            dispatch = cold;
        }
        var label = Emit(dispatch, legacy
            ? Call(Import("poc_enter", I32, I32, ptr), Num(id), pc)
            : Call(Import("poc_resume", I32, I32, ptr, ptr, I32), Num(id), pc, marker!, Num(cases.Count)));
        Emit(dispatch, new SwitchInst
        {
            Type = Void,
            Op = Opcode.Switch,
            Operands = [label],
            DefaultTarget = entry,
            Cases = cases.ToArray()
        });
        Console.Error.WriteLine($"  {f.Name} id={id} sites={cases.Count} spill slots={slots.Count}");
    }
}
