namespace Rulidot.Kernel.Modules
{
    /// <summary>A class that is the kernel's input driver in place of the standard one.</summary>
    [AttributeUsage(AttributeTargets.Class, Inherited = false)]
    public sealed class KernelInputAttribute : Attribute;

    /// <summary>A driver of the host's virtual input devices.</summary>
    public interface IInputDriver
    {
        void Configure(InputSetup devices);

        int Change(int mask, int slot, bool open);

        void Interrupt(InputEvents events);
    }

    /// <summary>What a driver declares its devices with.</summary>
    public readonly ref struct InputSetup;

    /// <summary>What a driver reads and reports events with.</summary>
    public readonly ref struct InputEvents;
}

namespace Rulidot.Kernel.Modules.Input
{
    /// <summary>The driver of the stand-in's standard provider.</summary>
    public sealed class StandardInputDriver : IInputDriver
    {
        public void Configure(InputSetup devices)
        {
        }

        public int Change(int mask, int slot, bool open) => open ? mask | (1 << slot) : mask & ~(1 << slot);

        public void Interrupt(InputEvents events)
        {
        }
    }

    /// <summary>The standard provider of <c>rulidot_input</c>, which the assembly names in its metadata.</summary>
    public static class InputProvider
    {
        public const string SourceHash = "the sources of a stand-in";
        public const string ImportModule = "rulidot_input";

        public static bool IsSupported => true;

        public static string Unsupported => "";

        public static InputImports Open() => new(new StandardInputDriver());
    }

    /// <summary>What answers the imports of <c>rulidot_input</c> for an instance of the kernel, with a driver.</summary>
    public sealed class InputImports(IInputDriver driver)
    {
        private const int Slots = 3;

        /// <summary>The driver, for the tests.</summary>
        public IInputDriver Driver => driver;

        public void Attach(nint memory, ulong size)
        {
        }

        public int Option(long address, long size) => 0;

        public int Text(int kind, int index, long address, long size) => -1;

        public void Close()
        {
        }

        public int Init(long available) => available < 0 ? -19 : 0;

        public int Change(int mask, int slot, int open) => driver.Change(mask, slot, open != 0) & ((1 << Slots) - 1);

        public void Interrupt(long address) => driver.Interrupt(default);
    }
}
