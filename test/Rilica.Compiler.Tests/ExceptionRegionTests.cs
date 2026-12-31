using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Runtime.Loader;
using Rilica.Compiler.Emit;

namespace Rilica.Compiler.Tests;

/// <summary>
/// Code that an exception may come out of, with what takes it (<see cref="ILBuilder.BeginTry"/>): a method is written to an
/// assembly and run.
/// </summary>
public class ExceptionRegionTests
{
    /// <summary>What the methods of the tests call: it throws for some numbers, and gives the others back.</summary>
    public static int Throws(int value) => value switch
    {
        1 => throw new InvalidOperationException(),
        2 => throw new ArgumentException("of a type that is derived from the one that is named", new FormatException()),
        3 => throw new NotSupportedException(),
        _ => value,
    };

    /// <summary>What the code of a test has to name.</summary>
    private sealed record Names(AssemblyWriter Writer, AssemblyReferenceHandle Framework, int Throws)
    {
        public int Exception(string name) => MetadataTokens.GetToken(Writer.GetTypeReference(Framework, "System", name));
    }

    /// <summary>Writes a method of an <c>int</c> that gives an <c>int</c>, with two locals of that type, and loads it.</summary>
    private static Func<int, int> Compile(Action<ILBuilder, Names> emit)
    {
        var writer = new AssemblyWriter("Rilica.Test.Regions", new Version(1, 0));
        var framework = writer.AddAssemblyReference("System.Runtime", new Version(10, 0), [0xB0, 0x3F, 0x5F, 0x7F, 0x11, 0xD5, 0x0A, 0x3A]);
        var tests = writer.AddAssemblyReference(typeof(ExceptionRegionTests).Assembly.GetName().Name!, new Version(1, 0));
        var type = writer.DefineType(
            "", "Code", TypeAttributes.Public | TypeAttributes.Abstract | TypeAttributes.Sealed, writer.GetTypeReference(framework, "System", "Object"));
        byte[] signature = Signature.Method(SigType.Int32, [SigType.Int32]);
        var method = new MethodDef
        {
            Name = "Run",
            Attributes = MethodAttributes.Public | MethodAttributes.Static | MethodAttributes.HideBySig,
            Signature = signature,
            LocalsSignature = Signature.Locals([SigType.Int32, SigType.Int32]),
            LocalCount = 2,
            InitLocals = true,
        };
        type.Methods.Add(method);
        writer.AssignHandles();

        var il = new ILBuilder();
        var holder = writer.GetTypeReference(tests, typeof(ExceptionRegionTests).Namespace!, nameof(ExceptionRegionTests));
        emit(il, new Names(writer, framework, writer.GetMemberReference(holder, nameof(Throws), signature)));
        method.Body = il.Assemble();

        using var stream = new MemoryStream();
        writer.Write(stream);
        stream.Position = 0;
        var context = new AssemblyLoadContext("regions", isCollectible: true);
        context.Resolving += static (_, name) => name.Name == typeof(ExceptionRegionTests).Assembly.GetName().Name ? typeof(ExceptionRegionTests).Assembly : null;
        return context.LoadFromStream(stream).GetType("Code", throwOnError: true)!.GetMethod("Run")!.CreateDelegate<Func<int, int>>();
    }

    /// <summary>Adds what a call of <see cref="Throws"/> gives to the first local, in a region that takes an exception and adds a number.</summary>
    private static void EmitCaught(ILBuilder il, Names names, string exception, int added)
    {
        var end = il.DefineLabel();
        il.BeginTry();
        il.LoadLocal(0);
        il.LoadArgument(0);
        il.EmitToken(ILOpCode.Call, names.Throws, 1, 1);
        il.Emit(ILOpCode.Add);
        il.StoreLocal(0);
        il.Branch(ILOpCode.Leave, end);
        il.BeginCatch(names.Exception(exception));
        il.Emit(ILOpCode.Pop);
        il.LoadLocal(0);
        il.LoadConstant(added);
        il.Emit(ILOpCode.Add);
        il.StoreLocal(0);
        il.Branch(ILOpCode.Leave, end);
        il.EndHandler();
        il.MarkLabel(end);
    }

    [Fact]
    public void ACatchTakesTheExceptionsOfItsType()
    {
        var run = Compile(static (il, names) =>
        {
            EmitCaught(il, names, nameof(SystemException), 100);
            il.LoadLocal(0);
            il.Emit(ILOpCode.Ret);
        });

        Assert.Equal(7, run(7));
        Assert.Equal(100, run(1));

        // (a type derived from the one that is named)
        Assert.Equal(100, run(2));
    }

    [Fact]
    public void ACatchLetsOtherExceptionsPass()
    {
        var run = Compile(static (il, names) =>
        {
            EmitCaught(il, names, nameof(ArgumentException), 100);
            il.LoadLocal(0);
            il.Emit(ILOpCode.Ret);
        });

        Assert.Equal(100, run(2));
        Assert.Throws<InvalidOperationException>(() => run(1));
        Assert.Throws<NotSupportedException>(() => run(3));
    }

    [Fact]
    public void ARegionInsideOfAnotherIsAskedFirst()
    {
        // The inner one takes some exceptions and throws one kind of them again, which the outer one has too; and both are
        // followed by code of the outer one's
        var run = Compile(static (il, names) =>
        {
            var end = il.DefineLabel();
            il.BeginTry();
            {
                var on = il.DefineLabel();
                var takes = il.DefineLabel();
                il.BeginTry();
                il.LoadArgument(0);
                il.EmitToken(ILOpCode.Call, names.Throws, 1, 1);
                il.StoreLocal(0);
                il.Branch(ILOpCode.Leave, on);
                il.BeginCatch(names.Exception(nameof(SystemException)));
                il.Emit(ILOpCode.Pop);
                il.LoadConstant(10);
                il.StoreLocal(1);
                il.LoadArgument(0);
                il.LoadConstant(1);
                il.Branch(ILOpCode.Beq, takes);
                il.Emit(ILOpCode.Rethrow);
                il.MarkLabel(takes);
                il.Branch(ILOpCode.Leave, on);
                il.EndHandler();
                il.MarkLabel(on);
            }

            il.LoadLocal(1);
            il.LoadConstant(1);
            il.Emit(ILOpCode.Add);
            il.StoreLocal(1);
            il.Branch(ILOpCode.Leave, end);
            il.BeginCatch(names.Exception(nameof(ArgumentException)));
            il.Emit(ILOpCode.Pop);
            il.LoadLocal(1);
            il.LoadConstant(100);
            il.Emit(ILOpCode.Add);
            il.StoreLocal(1);
            il.Branch(ILOpCode.Leave, end);
            il.EndHandler();
            il.MarkLabel(end);
            il.LoadLocal(0);
            il.LoadLocal(1);
            il.Emit(ILOpCode.Add);
            il.Emit(ILOpCode.Ret);
        });

        Assert.Equal(7 + 1, run(7));
        Assert.Equal(10 + 1, run(1));
        Assert.Equal(10 + 100, run(2));
        Assert.Throws<NotSupportedException>(() => run(3));
    }

    [Fact]
    public void AFinallyAroundACatchIsRunHoweverItIsLeft()
    {
        var run = Compile(static (il, names) =>
        {
            var end = il.DefineLabel();
            il.BeginTry();
            EmitCaught(il, names, nameof(ArgumentException), 100);
            il.Branch(ILOpCode.Leave, end);
            il.BeginFinally();
            il.LoadLocal(0);
            il.LoadConstant(1000);
            il.Emit(ILOpCode.Add);
            il.StoreLocal(0);
            il.EndFinally();
            il.MarkLabel(end);
            il.LoadLocal(0);
            il.Emit(ILOpCode.Ret);
        });

        Assert.Equal(1007, run(7));
        Assert.Equal(1100, run(2));
        Assert.Throws<InvalidOperationException>(() => run(1));
    }

    [Theory]
    [InlineData(3)]

    // (more than what the short form of the table of a method's regions can have)
    [InlineData(200)]
    public void AMethodHasAsManyRegionsAsItNeeds(int count)
    {
        var run = Compile((il, names) =>
        {
            for (int i = 0; i < count; i++)
            {
                EmitCaught(il, names, nameof(ArgumentException), i);
            }

            il.LoadLocal(0);
            il.Emit(ILOpCode.Ret);
        });

        Assert.Equal(7 * count, run(7));
        Assert.Equal(count * (count - 1) / 2, run(2));
        Assert.Throws<NotSupportedException>(() => run(3));
    }

    [Fact]
    public void WhereARegionBeginsAndEndsABlockOfTheJitDoes()
    {
        // The JIT counts them against what it optimizes: the code before the region, that of the try, the two of the handler
        // (what follows its branch is one more), and what comes after it
        var il = new ILBuilder();
        var end = il.DefineLabel();
        var taken = il.DefineLabel();
        il.Emit(ILOpCode.Nop);
        il.BeginTry();
        il.Emit(ILOpCode.Nop);
        il.Branch(ILOpCode.Leave, end);
        il.BeginCatch(0x01000001);
        il.Branch(ILOpCode.Brtrue, taken);
        il.Emit(ILOpCode.Rethrow);
        il.MarkLabel(taken);
        il.Branch(ILOpCode.Leave, end);
        il.EndHandler();
        il.MarkLabel(end);
        il.Emit(ILOpCode.Ret);

        Assert.Equal(6, il.Measure(new Dictionary<int, int>()).Blocks);
    }

    [Fact]
    public void AHandlerThatOnlyDropsTheExceptionHasItOnTheStack()
    {
        var il = new ILBuilder();
        var end = il.DefineLabel();
        il.BeginTry();
        il.Branch(ILOpCode.Leave, end);
        il.BeginCatch(1);
        il.Emit(ILOpCode.Pop);
        il.Branch(ILOpCode.Leave, end);
        il.EndHandler();
        il.MarkLabel(end);
        il.Emit(ILOpCode.Ret);
        Assert.Equal(1, il.Assemble().MaxStack);
    }

    [Fact]
    public void ARegionThatIsNotEndedIsAnError()
    {
        var il = new ILBuilder();
        il.BeginTry();
        il.Emit(ILOpCode.Ret);

        Assert.Throws<InvalidOperationException>(il.Assemble);
    }
}
