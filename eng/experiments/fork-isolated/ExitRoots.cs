using Rilica.IR;

// Find short replay paths for programs whose forked children do not return
// to the parent event loop. The only ABI assumption about fork is that the
// successful child receives zero. Unknown return paths are never roots.
sealed partial class ForkPass
{
    enum ChildPath { Exits, ReturnsZero, Unknown }

    sealed record Callback(int Index, Function[] Targets);

    static ChildPath OnZero(Function function, CallInst site, HashSet<Function> stops, Argument? callback = null)
    {
        var code = function.Blocks.SelectMany(b => b.Instructions).ToArray();
        // Track only non-escaping scalar slots with plain loads and stores.
        var slots = code.OfType<AllocaInst>().Where(a => a.AllocatedType is IntType).ToHashSet();
        foreach (var i in code)
            for (int n = 0; n < i.Operands.Length; ++n)
                if (i.Operands[n] is AllocaInst a && !(i is LoadInst && n == 0 || i is StoreInst && n == 1))
                    slots.Remove(a);

        bool returned = false;
        var work = new Queue<(BasicBlock Block, int Start, HashSet<Value> Zero)>();
        var incoming = new Dictionary<BasicBlock, HashSet<Value>>();
        work.Enqueue((site.Parent, site.Parent.Instructions.IndexOf(site) + 1, [site]));
        while (work.TryDequeue(out var path))
        {
            var (block, start, zero) = path;
            bool IsZero(Value v) => v is ConstantInt { IsZero: true } || zero.Contains(v);
            void Visit(BasicBlock next)
            {
                var facts = new HashSet<Value>(zero);
                foreach (var phi in next.Instructions.OfType<PhiInst>())
                {
                    int index = Array.IndexOf(phi.IncomingBlocks, block);
                    if (index >= 0 && IsZero(phi.Operands[index])) facts.Add(phi);
                    else facts.Remove(phi);
                }
                // Revisit only when another predecessor invalidates a fact.
                if (incoming.TryGetValue(next, out var known))
                {
                    if (known.IsSubsetOf(facts)) return;
                    facts.IntersectWith(known);
                }
                incoming[next] = facts;
                work.Enqueue((next, 0, new HashSet<Value>(facts)));
            }

            foreach (var i in block.Instructions.Skip(start))
            {
                if (i == site) return ChildPath.Unknown;
                if (i is PhiInst) continue;
                if (callback != null && i is CallInst call && call.Callee == callback) break;
                if (i is CallInst { Callee: Function f } && (f.IsNoReturn || stops.Contains(f))) break;
                zero.Remove(i);
                switch (i)
                {
                    case StoreInst { Operands: [var value, AllocaInst a] } when slots.Contains(a):
                        if (IsZero(value)) zero.Add(a);
                        else zero.Remove(a);
                        break;
                    case LoadInst { Operands: [AllocaInst slot] } when zero.Contains(slot):
                        zero.Add(i);
                        break;
                    case BranchInst { FalseTarget: null } br:
                        Visit(br.TrueTarget);
                        break;
                    case BranchInst br:
                        if (br.Operands[0] is ICmpInst cmp && cmp.Predicate is IntPredicate.Eq or IntPredicate.Ne
                            && IsZero(cmp.Operands[0]) && IsZero(cmp.Operands[1]))
                            Visit(cmp.Predicate == IntPredicate.Eq ? br.TrueTarget : br.FalseTarget!);
                        else
                        {
                            Visit(br.TrueTarget);
                            Visit(br.FalseTarget!);
                        }
                        break;
                    case SwitchInst sw:
                        if (IsZero(sw.Operands[0]))
                            Visit(sw.Cases.FirstOrDefault(c => c.Value.IsZero).Target ?? sw.DefaultTarget);
                        else
                        {
                            Visit(sw.DefaultTarget);
                            foreach (var item in sw.Cases) Visit(item.Target);
                        }
                        break;
                    case { Op: Opcode.Ret }:
                        if (i.Operands is not [var result] || !IsZero(result)) return ChildPath.Unknown;
                        returned = true;
                        break;
                    case { Op: Opcode.Unreachable }:
                        break;
                    case { IsTerminator: true }:
                        return ChildPath.Unknown;
                }
            }
        }
        return returned ? ChildPath.ReturnsZero : ChildPath.Exits;
    }

    static bool Scalar(IRType type) => type is PointerType or IntType { Bits: 1 or 8 or 16 or 32 or 64 };

    // Leave references (including function pointers) to the original intact.
    // Both the initial call and child replay enter the same generated export.
    void Wrap(Function original, int id, Callback? guard, bool isMain)
    {
        var signature = original.FunctionType;
        var implementation = Import($"poc_body_{id}", signature.Return, signature.Params);
        implementation.Arguments = original.Arguments;
        implementation.SetBlocks(original.Blocks);
        original.Blocks.Clear();
        original.Arguments = signature.Params.Select((t, i) => new Argument { Type = t, Index = i }).ToArray();

        static Value Convert(BasicBlock b, Value value, IRType target)
        {
            if (value.Type is IntType { Bits: 64 } && target is IntType { Bits: 64 }) return value;
            return Emit(b, new Instruction
            {
                Type = target, Operands = [value],
                Op = target is PointerType ? Opcode.IntToPtr : value.Type is PointerType ? Opcode.PtrToInt :
                    target is IntType { Bits: 64 } ? Opcode.ZExt : Opcode.Trunc
            });
        }

        string name = isMain ? "poc_main_resume" : $"poc_auto_{id}";
        ReplayEntries.Add(name);
        var entry = Import(name, I64, I64, I64, I64, I64, I64, I64);
        var body = entry.AddBlock(Block());
        var args = signature.Params.Select((t, i) => Convert(body, entry.Arguments[i], t)).ToArray();
        var result = Emit(body, Call(implementation, args));
        var none = new ConstantInt { Type = I64, Value = 0 };
        Value answer = signature.Return is VoidType ? none : Convert(body, result, I64);
        Emit(body, new Instruction { Op = Opcode.Ret, Type = Void, Operands = [answer] });

        var block = original.AddBlock(Block());
        var invoke = Import("poc_invoke", I64, I32, I64, I64, I64, I64, I64, I64);
        Value[] parameters = [Num(id), none, none, none, none, none, none];
        if (guard != null)
        {
            // An indirect call is a stop only for an actual non-returning
            // target. The negative entry number disables fork on a miss.
            var bit = new IntType { Bits = 1, Size = 1, StoreSize = 1, Align = 1 };
            parameters[0] = Num(~id);
            foreach (var target in guard.Targets)
            {
                var same = Emit(block, new ICmpInst { Type = bit, Op = Opcode.ICmp,
                    Predicate = IntPredicate.Eq, Operands = [original.Arguments[guard.Index], target] });
                parameters[0] = Emit(block, new Instruction { Type = I32, Op = Opcode.Select,
                    Operands = [same, Num(id), parameters[0]] });
            }
        }
        foreach (var a in original.Arguments) parameters[1 + a.Index] = Convert(block, a, I64);
        var call = Emit(block, Call(invoke, parameters));
        Emit(block, new Instruction { Op = Opcode.Ret, Type = Void,
            Operands = signature.Return is VoidType ? [] : [Convert(block, call, signature.Return)] });
    }

    public List<string> ReplayEntries { get; } = [];

    void FindRoots(Function[] definitions, Function clone, Function? main)
    {
        var stops = definitions.Where(f => f.Blocks.All(b => b.Terminator.Op != Opcode.Ret)).ToHashSet();
        var pid = definitions.Where(f => f.Name is "fork" or "_Fork").ToHashSet();
        var callers = definitions.SelectMany(f => Calls(f).Where(c => Direct(c.Callee) != null)
            .Select(c => (Caller: f, Site: c))).ToLookup(p => Direct(p.Site.Callee)!);
        var paths = new Dictionary<Function, Dictionary<CallInst, ChildPath>>();
        var guards = new Dictionary<Function, Callback>();
        var queue = new Queue<Function>(pid);
        while (queue.TryDequeue(out var target))
        {
            foreach (var (caller, site) in callers[target])
            {
                if (caller.Name is "fork" or "_Fork") continue;
                var path = OnZero(caller, site, stops);
                if (path != ChildPath.Exits)
                {
                    foreach (var arg in Calls(caller).Select(c => c.Callee).OfType<Argument>().Distinct())
                    {
                        if (guards.TryGetValue(caller, out var prior) && prior.Index != arg.Index) continue;
                        if (OnZero(caller, site, stops, arg) != ChildPath.Exits) continue;
                        var targets = callers[caller].Where(p => p.Site.Operands.Length > arg.Index)
                            .Select(p => Direct(p.Site.Operands[arg.Index])).OfType<Function>()
                            .Where(f => f.IsNoReturn || stops.Contains(f)).Distinct().ToArray();
                        if (targets.Length == 0) continue;
                        guards[caller] = new Callback(arg.Index, targets);
                        Console.Error.WriteLine($"  guard {caller.Name} arg={arg.Index} targets={string.Join(',', targets.Select(f => f.Name))}");
                        path = ChildPath.Exits;
                        break;
                    }
                }
                Console.Error.WriteLine($"  {caller.Name} -> {target.Name}: {path}");
                if (!paths.TryGetValue(caller, out var sites)) paths[caller] = sites = [];
                sites.Add(site, path);
                if (path == ChildPath.ReturnsZero && pid.Add(caller)) queue.Enqueue(caller);
            }
        }
        var roots = paths.Where(p => p.Value.Values.All(v => v == ChildPath.Exits))
            .Select(p => p.Key).Where(f => !f.FunctionType.IsVarArg && f.Arguments.Length <= 6 &&
                (f.FunctionType.Return is VoidType || Scalar(f.FunctionType.Return)) &&
                f.Arguments.All(a => Scalar(a.Type) && !a.Attributes.IsStructReturn && a.Attributes.ByValType == null)).ToArray();
        // Keep short exit paths separate. Only fallback paths reaching main
        // need the caller frames above the fork helper.
        var resumable = new HashSet<Function>(pid);
        var indirect = main == null ? [] : DispatchTargets(definitions, callers);
        IEnumerable<Function> Targets(CallInst call) =>
            Direct(call.Callee) is { } direct ? [direct] : indirect.GetValueOrDefault(call) ?? [];
        if (main != null)
        {
            var dispatchers = indirect.SelectMany(pair => pair.Value.Select(target =>
                (Target: target, Site: pair.Key))).ToLookup(p => p.Target, p => (p.Site.Parent.Parent, p.Site));
            var uncertain = new HashSet<Function>();
            var upstream = new Queue<Function>(pid);
            while (upstream.TryDequeue(out var callee))
            {
                foreach (var (caller, site) in callers[callee].Concat(dispatchers[callee]))
                {
                    if (caller == main || caller.Name is "fork" or "_Fork") continue;
                    // An additional returning path invalidates a short entry
                    // or a zero-return assumption, including in its callers.
                    if (!uncertain.Contains(callee) && paths.TryGetValue(caller, out var known) &&
                        known.TryGetValue(site, out var path) && (path == ChildPath.ReturnsZero ||
                            path == ChildPath.Exits && roots.Contains(caller))) continue;
                    if (!uncertain.Add(caller)) continue;
                    resumable.Add(caller);
                    upstream.Enqueue(caller);
                }
            }
            roots = roots.Where(f => f != main && !uncertain.Contains(f)).ToArray();
            if (Calls(main).SelectMany(Targets).Any(resumable.Contains))
                roots = [main, .. roots];
        }
        if (roots.Length == 0) throw new NotSupportedException("No child exit boundary found");
        // Only rewrite forwarders that actually lead to a selected entry.
        var needed = new HashSet<Function>(roots);
        var pending = new Queue<Function>(roots);
        while (pending.TryDequeue(out var caller))
            foreach (var f in Calls(caller).SelectMany(Targets))
                if (resumable.Contains(f) && needed.Add(f)) pending.Enqueue(f);
        if (!needed.Any(f => Calls(f).Any(c => c.Callee == clone))) throw new NotSupportedException("missing clone path");
        var ids = roots.Concat(definitions.Where(needed.Contains)).Distinct()
            .Select((f, index) => (f, id: index + 1)).ToDictionary(pair => pair.f, pair => pair.id);
        var enter = Import("poc_edge", I32, I32, I32);
        var leave = Import("poc_restore", Void, I32);
        foreach (var (f, id) in ids)
        {
            if (pid.Contains(f) && paths.TryGetValue(f, out var uses) && uses.Values.Contains(ChildPath.Unknown))
                throw new NotSupportedException($"uncertain PID propagation in {f.Name}");
            if (!roots.Contains(f) && guards.ContainsKey(f) && pid.Contains(f))
                throw new NotSupportedException($"conditional PID propagation in {f.Name}");
            var edges = Calls(f).Where(c => c.Callee == clone || Targets(c).Any(resumable.Contains)).ToArray();
            Rewrite(f, id, edges);
            foreach (var edge in edges)
            {
                Value target;
                if (Direct(edge.Callee) is { } direct)
                    target = Num(direct == clone ? -1 : ids[direct]);
                else
                {
                    var choices = indirect[edge].Where(resumable.Contains).ToArray();
                    Console.Error.WriteLine($"  indirect {f.Name} -> {string.Join(',', choices.Select(c => c.Name))}");
                    target = Guard(edge, choices, ids);
                }
                var check = Call(enter, Num(id), target);
                var restore = Call(leave, check);
                check.Parent = restore.Parent = edge.Parent;
                var code = edge.Parent.Instructions;
                int at = code.IndexOf(edge);
                code.Insert(at, check);
                code.Insert(at + 2, restore);
            }
        }
        foreach (var f in roots)
        {
            Console.Error.WriteLine($"  auto[{ReplayEntries.Count}]={f.Name}");
            Wrap(f, ReplayEntries.Count, guards.GetValueOrDefault(f), f == main);
        }
        Console.Error.WriteLine($"rewritten={ids.Count}/{definitions.Length} entries={ReplayEntries.Count}");
    }
}
