using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.Loader;

namespace Rilica.TestSupport;

/// <summary>
/// Reads a profile as .NET's compilers ahead of time do (<c>.mibc</c>): how often the ways between the blocks of an assembly's methods were
/// taken. Each name and signature in it is looked up in the assembly itself, so one that is not there fails.
/// </summary>
public static class ProfileCounts
{
    /// <summary>A way by the offsets in the method's code at which its two blocks begin, and how often it was taken.</summary>
    public readonly record struct Way(int From, int To, long Count);

    public static Dictionary<MethodBase, Way[]> Of(Assembly assembly, byte[] profile)
    {
        // (one of its own for each, as the profiles of an assembly have one name)
        var context = new AssemblyLoadContext("profile", isCollectible: true);
        context.Resolving += (_, name) => name.Name == assembly.GetName().Name ? assembly : AssemblyLoadContext.GetLoadContext(assembly)!.LoadFromAssemblyName(name);
        var module = context.LoadFromStream(new MemoryStream(profile)).ManifestModule;
        var methods = new Dictionary<MethodBase, Way[]>();
        var lists = Constants(module, module.GetMethod("AssemblyDictionary")!);
        foreach (var pair in lists.Chunk(2))
        {
            // (the assemblies whose types the list names, and the list)
            if (pair is not [string names, MethodBase list] || names != assembly.GetName().Name + ";" || !list.Name.StartsWith($"Assemblies_{names}_", StringComparison.Ordinal))
            {
                throw new BadImageFormatException("the dictionary of the profile is not one of lists by assembly");
            }

            MethodBase? method = null;
            var fields = new List<long>();
            foreach (object constant in Constants(module, (MethodInfo)list))
            {
                switch (constant)
                {
                    case MethodBase next:
                        method = next;
                        break;
                    case "InstrumentationDataStart":
                        fields.Clear();
                        break;
                    case "InstrumentationDataEnd":
                        methods.Add(method!, [.. fields.Chunk(6).Select(static record => record is [15, var from, 0x182, 1, var to, var count]
                            ? new Way((int)from, (int)to, count)
                            : throw new BadImageFormatException("a record of the profile is no count of a way"))]);
                        break;
                    case long number:
                        fields.Add(number);
                        break;
                }
            }
        }

        return methods;
    }

    /// <summary>What a method loads: strings, methods and numbers.</summary>
    private static List<object> Constants(Module module, MethodInfo method)
    {
        var constants = new List<object>();
        foreach (var (op, operand) in MethodCode.InstructionsOf(method))
        {
            if (op == OpCodes.Ldstr)
            {
                constants.Add(module.ResolveString(BitConverter.ToInt32(operand)));
            }
            else if (op == OpCodes.Ldtoken)
            {
                constants.Add(module.ResolveMethod(BitConverter.ToInt32(operand))!);
            }
            else if (op == OpCodes.Ldc_I4 || op == OpCodes.Ldc_I8 || op == OpCodes.Ldc_I4_S)
            {
                constants.Add(operand.Length switch { 1 => (sbyte)operand[0], 4 => BitConverter.ToInt32(operand), _ => BitConverter.ToInt64(operand) });
            }
            else if (op.Value >= OpCodes.Ldc_I4_M1.Value && op.Value <= OpCodes.Ldc_I4_8.Value)
            {
                constants.Add((long)(op.Value - OpCodes.Ldc_I4_0.Value));
            }
        }

        return constants;
    }
}
