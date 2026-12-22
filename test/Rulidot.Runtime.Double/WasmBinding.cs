namespace Rulidot.Runtime.Execution;

/// <summary>
/// What Rulidot's host asks of the code compiled for it, by a class of the compiled assembly (<c>Wasm.Binding</c>).
/// The <c>state</c> is the instance's state object, or null where the state is static fields.
/// </summary>
public abstract unsafe class WasmBinding
{
    public abstract object? NewState();

    public abstract void SetMemory(object? state, byte* memory, ulong size, ulong limit1, ulong limit2, ulong limit4, ulong limit8, ulong addressMask);

    public abstract bool SetImport(object? state, int import, Delegate function);

    public abstract Type? ImportType(int import);

    public abstract bool SetImportStub(object? state, int import, string message, long value, bool returns);

    public abstract void OpenStaticImports(object? state, Dictionary<string, object> opened);

    public abstract object GetGlobal(object? state, int global);

    public abstract void SetGlobal(object? state, int global, object value);

    public abstract void Fill(nint[] functions);

    public abstract void SetTable(object? state, FunctionTable table, nint address);

    public abstract void SetPassiveData(object? state, byte[]?[] data);

    public abstract void Start(object? state);

    public abstract Delegate? Export(object? state, int export);

    public abstract void Clear(object? state);
}
