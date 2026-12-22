namespace Rilica.Samples.KernelBoot;

/// <summary>How the kernel as a whole ended: the first of its CPUs to end decides.</summary>
internal sealed class KernelExit
{
    private readonly ManualResetEventSlim _exited = new();
    private int _code = -1;

    public void Exit(int code)
    {
        Interlocked.CompareExchange(ref _code, code, -1);
        _exited.Set();
    }

    public int Wait(TimeSpan timeout) => _exited.Wait(timeout) ? _code : Hosts.TimedOut;
}

/// <summary>
/// The tasks of one CPU of the kernel, each on a thread of its own. One of them runs at a time: a switch wakes the
/// thread of the next task and parks the caller's, so that a task's frames (the compiled kernel's, with their locals)
/// stay where they are until the task runs again. That is the contract of the import <c>wasm_switch_to</c>.
/// </summary>
internal sealed class TaskSwitcher(Cpu cpu, KernelExit exit)
{
    private const int StackSize = 16 << 20;

    private sealed class KernelTask
    {
        public long Address;
        public readonly SemaphoreSlim Wake = new(0);

        /// <summary>The task that switched to this one, which the pending switch of this one returns.</summary>
        public long Last;

        public bool IsDropped;
    }

    /// <summary>Ends a task's thread from inside the kernel's frames.</summary>
    private sealed class TaskEndedException : Exception;

    [ThreadStatic]
    private static KernelTask? t_task;

    private readonly Dictionary<long, KernelTask> _tasks = [];

    public long Switches { get; private set; }
    public int TasksStarted { get; private set; } = 1;

    /// <summary>Runs the CPU's entry on the thread of its first task.</summary>
    public void Start(Action entry) =>
        new Thread(() => Run(new KernelTask(), entry), StackSize) { IsBackground = true, Name = $"cpu {cpu.Number} task 0" }.Start();

    private void Run(KernelTask task, Action body)
    {
        t_task = task;
        Hosts.Current = cpu;
        try
        {
            body();
            exit.Exit(0);
        }
        catch (TaskEndedException)
        {
        }
        catch (KernelExitException e)
        {
            exit.Exit(e.Code);
        }
        catch (Exception e)
        {
            Console.Error.WriteLine($"[host] cpu {cpu.Number}, task 0x{task.Address:x}: {e.GetType().Name}: {e.Message}");
            Console.Error.WriteLine(string.Join('\n', (e.StackTrace ?? "").Split('\n').Take(24)));
            exit.Exit(Hosts.Trapped);
        }
    }

    /// <summary><c>wasm_stack_drop</c>: a task will not run on its stack again, and its thread ends.</summary>
    public void Drop(long task)
    {
        if (_tasks.Remove(task, out var dropped))
        {
            dropped.IsDropped = true;
            dropped.Wake.Release();
        }
    }

    /// <summary><c>wasm_switch_to</c>: called on the thread of <paramref name="previous"/>.</summary>
    public long SwitchTo(long previous, long next, int nextIsNew, int previousIsDead)
    {
        var current = t_task!;
        current.Address = previous;
        _tasks[previous] = current;
        Switches++;

        if (nextIsNew != 0)
        {
            // A task that never ran, or one that starts again on a fresh stack: its old thread, if any, ends
            if (_tasks.TryGetValue(next, out var old))
            {
                old.IsDropped = true;
                old.Wake.Release();
            }

            var started = new KernelTask { Address = next };
            _tasks[next] = started;
            TasksStarted++;
            new Thread(() => Run(started, () => cpu.RetFromFork(previous, next)), StackSize) { IsBackground = true, Name = $"cpu {cpu.Number} task 0x{next:x}" }.Start();
        }
        else
        {
            var resumed = _tasks[next];
            resumed.Last = previous;
            resumed.Wake.Release();
        }

        if (previousIsDead != 0)
        {
            if (_tasks.TryGetValue(previous, out var mapped) && mapped == current)
            {
                _tasks.Remove(previous);
            }

            throw new TaskEndedException();
        }

        current.Wake.Wait();
        if (current.IsDropped)
        {
            throw new TaskEndedException();
        }

        return current.Last;
    }
}
