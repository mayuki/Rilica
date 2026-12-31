using Rilica.IR;

namespace Rilica.Compiler;

/// <summary>Tracks each operand occurrence while ValuesAtUses moves computations to their users.</summary>
internal sealed class InstructionUsers(Function function)
{
    // Most definitions have at most one user. Only allocate a list when a second
    // use arrives or the caller needs to inspect or edit the uses.
    private struct Entry
    {
        public Instruction? Single;
        public List<Instruction>? Users;
    }

    private readonly Entry[] _entries = new Entry[FunctionCompiler.NumberInstructions(function)];
    private Dictionary<Value, List<Instruction>>? _unnumbered;

    public void Add(Value value, Instruction user)
    {
        // Arguments and copies made during this pass have no slot in the original function.
        if (value is not Instruction { Id: >= 0 } definition)
        {
            _unnumbered ??= new(ReferenceEqualityComparer.Instance);
            if (!_unnumbered.TryGetValue(value, out var users))
            {
                _unnumbered[value] = users = [];
            }

            users.Add(user);
            return;
        }

        ref var entry = ref _entries[definition.Id];
        if (entry.Users is { } list)
        {
            list.Add(user);
        }
        else if (entry.Single is { } first)
        {
            entry.Users = new List<Instruction>(2) { first, user };
            entry.Single = null;
        }
        else
        {
            entry.Single = user;
        }
    }

    public bool HasSingleLocalUse(Instruction value)
    {
        ref var entry = ref _entries[value.Id];
        var single = entry.Single ?? (entry.Users is [var only] ? only : null);
        return single is not null and not PhiInst && single.Parent == value.Parent;
    }

    public List<Instruction>? Get(Value value)
    {
        if (value is not Instruction { Id: >= 0 } definition)
        {
            return _unnumbered?.GetValueOrDefault(value);
        }

        ref var entry = ref _entries[definition.Id];
        if (entry.Single is { } single)
        {
            entry.Users = [single];
            entry.Single = null;
        }

        return entry.Users;
    }
}
