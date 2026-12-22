namespace Rilica.Samples.KernelBoot;

/// <summary>
/// The kernel's tasks, each on a thread of its own. One runs at a time: a switch wakes the thread of the next task
/// and parks the caller's, so that a task's frames (the compiled kernel's, with their locals) stay where they are
/// until the task runs again. That is the contract of the import <c>wasm_switch_to</c>.
/// </summary>
internal sealed class TaskSwitcher(Action<long, long> retFromFork)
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
    private readonly ManualResetEventSlim _exited = new();
    private int _exitCode = -1;

    public long Switches { get; private set; }
    public int TasksStarted { get; private set; } = 1;

    /// <summary>Runs the kernel's entry on the first task's thread and waits for the kernel to end.</summary>
    public int RunFirst(Action start, TimeSpan timeout)
    {
        var first = new KernelTask();
        new Thread(() => Run(first, start), StackSize) { IsBackground = true, Name = "task 0" }.Start();
        return _exited.Wait(timeout) ? _exitCode : Hosts.TimedOut;
    }

    private void Run(KernelTask task, Action body)
    {
        t_task = task;
        try
        {
            body();
            Exit(0);
        }
        catch (TaskEndedException)
        {
        }
        catch (KernelExitException e)
        {
            Exit(e.Code);
        }
        catch (Exception e)
        {
            Console.Error.WriteLine($"[host] task 0x{task.Address:x}: {e.GetType().Name}: {e.Message}");
            Console.Error.WriteLine(string.Join('\n', (e.StackTrace ?? "").Split('\n').Take(24)));
            Exit(Hosts.Trapped);
        }
    }

    private void Exit(int code)
    {
        Interlocked.CompareExchange(ref _exitCode, code, -1);
        _exited.Set();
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
            new Thread(() => Run(started, () => retFromFork(previous, next)), StackSize) { IsBackground = true, Name = $"task 0x{next:x}" }.Start();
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
