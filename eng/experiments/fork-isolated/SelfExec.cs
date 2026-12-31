using System.Reflection;
using System.Text;
using System.Text.Json;
using Rilica.LinuxSyscalls;
using Rilica.Runtime;

public static partial class Bridge
{
    static MethodInfo initialize = null!;
    static string? self;

    // Only the original assembly is executable. Never look up host commands.
    static void ConfigureExec(LinuxSyscallHost host, string image)
    {
        if (Environment.GetEnvironmentVariable("FORKLAB_EXEC_SELF") == "1")
            self = Path.GetFullPath(image);
        if (Environment.GetEnvironmentVariable("FORKLAB_ENV") is string file)
            foreach (var (key, value) in JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(file))!)
                host.EnvironmentVariables[key] = value;
    }

    // A successful exec leaves the old guest stack, including any active
    // fork wrapper. Resume at musl startup on the same virtual process.
    sealed class NewImage(LinearMemory memory, object state, LinuxSyscallHost host) : Exception
    {
        public void Install(Process p)
        {
            lock (p.Gate)
            {
                p.Host.Dispose();
                p.Mem.Dispose();
                (p.Host, p.Mem, p.State) = (host, memory, state);
                p.Saved = null;
                p.Active.Clear();
                p.Boundary = null;
                p.EntrySP = p.StackLow = p.StackHigh = p.MainTP = p.MainDelta = p.LeafSP = 0;
                p.Depth = expected = 0;
                EnableThreads(p);
            }
        }
    }

    static int RunImages(Process p, Action<long> run)
    {
        while (true)
        {
            try { return RunMain(p, () => p.Host.Run(run)); }
            catch (NewImage replacement)
            {
                replacement.Install(p);
                run = ptr => Invoke(start, ptr, p.State);
            }
        }
    }

    sealed class InvalidVector(int error) : Exception
    {
        public int Error => error;
    }

    static readonly UTF8Encoding utf8 = new(false, true);

    static long SelfExec(long path, long argv, long envp)
    {
        var p = current;
        if (worker != null || p.Running.CurrentCount != 1 || p.Saved != null) return -38;
        var mem = p.Mem;
        int remaining = 2 << 20;
        string Read(long address)
        {
            if (address <= 0 || address >= mem.Size) throw new InvalidVector(-14);
            var bytes = mem.GetSpan(address, (int)Math.Min(131072, mem.Size - address));
            int length = bytes.IndexOf((byte)0);
            if (length < 0 || (remaining -= length + 1) < 0) throw new InvalidVector(-7);
            return utf8.GetString(bytes[..length]);
        }
        IEnumerable<string> Strings(long vector)
        {
            if (vector == 0) yield break;
            for (int i = 0; i < 16384; ++i, vector += 8)
            {
                if (vector <= 0 || vector > mem.Size - 8) throw new InvalidVector(-14);
                long address = mem.ReadInt64(vector);
                if (address == 0) yield break;
                yield return Read(address);
            }
            throw new InvalidVector(-7);
        }

        string[] args;
        Dictionary<string, string> env = new(StringComparer.Ordinal);
        try
        {
            string name = Read(path);
            if (name != self)
            {
                if (trace) Console.Error.WriteLine($"exec denied pid={p.Pid} path={name}");
                return -2;
            }
            args = [.. Strings(argv)];
            foreach (string item in Strings(envp))
            {
                int split = item.IndexOf('=');
                if (split <= 0 || !env.TryAdd(item[..split], item[(split + 1)..])) return -22;
            }
        }
        catch (InvalidVector ex) { return ex.Error; }
        catch (DecoderFallbackException) { return -22; }

        var memory = Allocate(mem.Size);
        var host = new LinuxSyscallHost(memory, p.Minimum);
        object state;
        try
        {
            state = Invoke(initialize, memory);
            if (Environment.GetEnvironmentVariable("FORKLAB_PORTABLE") == "1") host.UsePortableDescriptors();
            host.HasNetwork = p.Host.HasNetwork;
            host.Arguments.AddRange(args.Length == 0 ? [""] : args);
            foreach (var (key, value) in env) host.EnvironmentVariables[key] = value;
            host.Inherit(p.Host, exec: true);
        }
        catch
        {
            host.Dispose();
            memory.Dispose();
            throw;
        }
        if (trace) Console.Error.WriteLine($"exec pid={p.Pid} ppid={p.Parent} argc={args.Length} command={args.ElementAtOrDefault(1)}");
        throw new NewImage(memory, state, host);
    }
}
