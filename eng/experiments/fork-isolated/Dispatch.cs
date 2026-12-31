using Rilica.IR;

sealed partial class ForkPass
{
    static Function? Direct(Value value)
    {
        if (value is not GlobalValue global) return null;
        var resolved = global.Resolved ?? global;
        if (resolved is GlobalAlias { Aliasee: Function target }) resolved = target.Resolved ?? target;
        return resolved as Function;
    }

    static bool Matches(FunctionType site, FunctionType target)
    {
        static bool Same(IRType a, IRType b) => (a, b) switch
        {
            (PointerType, PointerType) or (VoidType, VoidType) => true,
            (IntType x, IntType y) => x.Bits == y.Bits,
            _ => false
        };
        return !site.IsVarArg && !target.IsVarArg && Same(site.Return, target.Return) &&
            site.Params.Length == target.Params.Length && site.Params.Zip(target.Params, Same).All(match => match);
    }

    // A candidate must have an address visible along the pointer's data flow.
    // Treat a whole dispatch table as a set. This is deliberately incomplete:
    // a store through an unknown alias, for example, can supply other values.
    static Dictionary<CallInst, Function[]> DispatchTargets(Function[] functions,
        ILookup<Function, (Function Caller, CallInst Site)> callers)
    {
        static Value Storage(Value address)
        {
            while (address is Instruction { Op: Opcode.GetElementPtr } gep) address = gep.Operands[0];
            return address;
        }
        var writes = functions.SelectMany(f => f.Blocks).SelectMany(b => b.Instructions)
            .OfType<StoreInst>().Where(s => s.Operands[0].Type is PointerType)
            .ToArray();
        var stores = writes.ToLookup(s => Storage(s.Operands[1]));
        // Option parsers may fill a local function pointer through its
        // address stored next to the candidate callbacks in a local table.
        var tables = writes.Where(s => s.Operands[0] is AllocaInst && Storage(s.Operands[1]) is AllocaInst)
            .ToLookup(s => s.Operands[0], s => Storage(s.Operands[1]));
        var result = new Dictionary<CallInst, Function[]>();
        foreach (var function in functions)
        foreach (var site in Calls(function))
        {
            if (site.Callee is GlobalValue or InlineAsm) continue;
            var candidates = new HashSet<Function>();
            var seen = new HashSet<Value>();
            var work = new Stack<(Function, Value)>();
            work.Push((function, site.Callee));
            while (work.TryPop(out var item))
            {
                var (owner, value) = item;
                if (!seen.Add(value)) continue;
                if (value is GlobalValue { Resolved: { } binding } && binding != value)
                {
                    work.Push((owner, binding));
                    continue;
                }
                foreach (var store in stores[value])
                    work.Push((store.Parent.Parent, store.Operands[0]));
                foreach (var table in tables[value]) work.Push((owner, table));
                switch (value)
                {
                    case Function f when !f.IsDeclaration && Matches(site.FunctionType, f.FunctionType):
                        candidates.Add(f);
                        break;
                    case GlobalVariable { Initializer: { } initializer }:
                        work.Push((owner, initializer));
                        break;
                    case GlobalAlias alias:
                        work.Push((owner, alias.Aliasee));
                        break;
                    case ConstantAggregate aggregate:
                        foreach (var element in aggregate.Elements) work.Push((owner, element));
                        break;
                    case ConstantExpr expr:
                        foreach (var operand in expr.Operands) work.Push((owner, operand));
                        break;
                    case Argument arg:
                        foreach (var (caller, call) in callers[owner])
                            if (call.Operands.Length > arg.Index) work.Push((caller, call.Operands[arg.Index]));
                        break;
                    case Instruction { Op: Opcode.Load or Opcode.GetElementPtr or Opcode.BitCast or Opcode.Select or Opcode.Phi } inst:
                        foreach (var operand in inst.Operands)
                            if (operand.Type is PointerType) work.Push((owner, operand));
                        break;
                }
            }
            if (candidates.Count > 0) result.Add(site, candidates.ToArray());
        }
        return result;
    }

    // Check the actual saved address. Zero disables snapshots for anything
    // outside this site's selected targets, including other type matches.
    static Value Guard(CallInst site, Function[] targets, Dictionary<Function, int> ids)
    {
        var bit = new IntType { Bits = 1, Size = 1, StoreSize = 1, Align = 1 };
        var code = site.Parent.Instructions;
        int at = code.IndexOf(site);
        Value result = Num(0);
        foreach (var target in targets)
        {
            var same = new ICmpInst { Type = bit, Op = Opcode.ICmp, Parent = site.Parent,
                Predicate = IntPredicate.Eq, Operands = [site.Callee, target] };
            code.Insert(at++, same);
            var select = new Instruction { Type = I32, Op = Opcode.Select, Parent = site.Parent,
                Operands = [same, Num(ids[target]), result] };
            code.Insert(at++, select);
            result = select;
        }
        return result;
    }
}
