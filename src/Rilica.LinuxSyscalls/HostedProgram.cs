namespace Rilica.LinuxSyscalls;

/// <summary>
/// A program that <c>rilica compile --hosted</c> has compiled, for an application to run inside of its own process, as often as
/// it likes and several times at once. Each run has its own data, which is given back with all that the program has asked for
/// when it has ended.
/// </summary>
/// <remarks>
/// A program is no process here, and nothing protects the application from it: a wrong pointer of the program's, or a recursion
/// without an end, ends the process as it would end one of the program's own.
/// </remarks>
public sealed class HostedProgram
{
    private readonly unsafe delegate*<ProgramInstance> _create;

    /// <summary>Is called by the assembly of the program, which has it in a property <c>Program</c>.</summary>
    /// <param name="create">What makes the program's data anew for a run.</param>
    public unsafe HostedProgram(string name, delegate*<ProgramInstance> create)
    {
        ArgumentNullException.ThrowIfNull(name);
        Name = name;
        _create = create;
    }

    /// <summary>The program's name.</summary>
    public string Name { get; }

    /// <summary>What makes the program's data anew for a run.</summary>
    internal unsafe delegate*<ProgramInstance> Create => _create;

    /// <inheritdoc cref="RunAsync(ProgramOptions, CancellationToken)"/>
    /// <param name="arguments">The program's arguments, without its name.</param>
    public Task<int> RunAsync(IReadOnlyList<string> arguments, CancellationToken cancellationToken = default) =>
        RunAsync(new ProgramOptions { Arguments = arguments }, cancellationToken);

    /// <summary>Runs the program, and returns what it has ended with.</summary>
    /// <param name="options">What it is run with.</param>
    /// <param name="cancellationToken">Stops the program (<see cref="RunningProgram.StopAsync"/>).</param>
    /// <returns>The program's exit code (<see cref="RunningProgram.Completion"/>).</returns>
    /// <exception cref="OperationCanceledException">The program was stopped, and has ended.</exception>
    /// <exception cref="ProgramFailedException">The program did what ends a process.</exception>
    /// <exception cref="TimeoutException">The program was to be stopped, and could not be.</exception>
    public async Task<int> RunAsync(ProgramOptions options, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var program = Start(options);
        var isToStop = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using (cancellationToken.UnsafeRegister(static state => ((TaskCompletionSource)state!).TrySetResult(), isToStop))
        {
            if (await Task.WhenAny(program.Completion, isToStop.Task).ConfigureAwait(false) == program.Completion)
            {
                return await program.Completion.ConfigureAwait(false);
            }
        }

        ProgramFailedException? failure = null;
        try
        {
            await program.StopAsync().ConfigureAwait(false);
        }
        catch (ProgramFailedException exception)
        {
            failure = exception;
        }

        throw new OperationCanceledException($"The program {Name} was stopped.", failure, cancellationToken);
    }

    /// <summary>Starts the program, and returns what the application has to do with it while it runs.</summary>
    /// <exception cref="DirectoryNotFoundException"><see cref="ProgramOptions.WorkingDirectory"/> does not exist.</exception>
    public unsafe RunningProgram Start(ProgramOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        return new RunningProgram(Name, _create, options);
    }
}

/// <summary>
/// A run of a <see cref="HostedProgram"/>. To dispose it stops the program, if that runs yet, and waits for its end.
/// </summary>
public sealed class RunningProgram : IAsyncDisposable
{
    private readonly TaskCompletionSource<int> _completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly LinuxSyscallHost _host = LinuxSyscallHost.CreateForHosted();
    private readonly ProgramSignal _stopSignal;
    private readonly TimeSpan _stopTimeout, _killTimeout;
    private readonly Lock _lock = new();
    private readonly ProgramNetwork? _network;
    private Task<int>? _stopping;

    internal unsafe RunningProgram(string name, delegate*<ProgramInstance> create, ProgramOptions options)
    {
        (Name, _network) = (name, options.Network);
        (_stopSignal, _stopTimeout, _killTimeout) = (options.StopSignal, options.StopTimeout, options.KillTimeout);
        try
        {
            _host.StartHosted(name, create, options, End);
        }
        catch
        {
            _host.Dispose();
            throw;
        }
    }

    /// <summary>The program's name.</summary>
    public string Name { get; }

    /// <summary>
    /// Ends when the program has, with its exit code: what its <c>main</c> returned or it gave <c>exit</c>, or 128 and
    /// the number of the signal that ended it. By then its memory is given back, its files are closed, and the streams that it was
    /// given are not used any more: but for one that does not leave off reading or writing within a second when its
    /// <see cref="CancellationToken"/> says so, which still does what it was asked for last.
    /// </summary>
    /// <exception cref="ProgramFailedException">The program did what ends a process.</exception>
    public Task<int> Completion => _completion.Task;

    internal HostDescriptors Descriptors => _host.SystemDescriptors;

    /// <summary>
    /// Connects to the program at a port that it listens at in its <see cref="ProgramOptions.Network"/>, and waits until it does. It
    /// can be the whole of a <see cref="System.Net.Http.SocketsHttpHandler.ConnectCallback"/>.
    /// </summary>
    /// <param name="cancellationToken">Ends the wait for the program to listen.</param>
    /// <returns><inheritdoc cref="ProgramNetwork.ConnectAsync(int, CancellationToken)" path="/returns/node()"/></returns>
    /// <exception cref="InvalidOperationException">The program was started without a <see cref="ProgramOptions.Network"/>.</exception>
    /// <exception cref="System.Net.Sockets.SocketException">The program has ended, or the system could not connect to it.</exception>
    public ValueTask<Stream> ConnectAsync(int port, CancellationToken cancellationToken = default) =>
        NetworkOfProgram.ConnectAsync(port, this, cancellationToken);

    /// <summary>Waits until the program listens at a port in its <see cref="ProgramOptions.Network"/>.</summary>
    /// <inheritdoc cref="ConnectAsync" path="/exception"/>
    public async Task WaitForListenerAsync(int port, CancellationToken cancellationToken = default) =>
        await NetworkOfProgram.FindListenerAsync(port, this, cancellationToken).ConfigureAwait(false);

    private ProgramNetwork NetworkOfProgram => _network
        ?? throw new InvalidOperationException($"The program {Name} has no network of its own: {nameof(ProgramOptions)}.{nameof(ProgramOptions.Network)} gives it one.");

    /// <summary>
    /// Sends the program a signal, which does what the program has said that it does, or what it does to a process of Linux. It
    /// has come when this returns, and the program takes it when it next waits or makes a system call; one that has handlers for
    /// signals, also while it computes. Once the program has ended, this does nothing.
    /// </summary>
    public void SendSignal(ProgramSignal signal)
    {
        if (!Enum.IsDefined(signal))
        {
            throw new ArgumentOutOfRangeException(nameof(signal), signal, null);
        }

        _host.SendToHosted((int)signal);
    }

    /// <summary>
    /// Stops the program: sends it <see cref="ProgramOptions.StopSignal"/>, and ends it at its next system call if it
    /// still runs after <see cref="ProgramOptions.StopTimeout"/>.
    /// </summary>
    /// <returns>What the program has ended with (<see cref="Completion"/>).</returns>
    /// <exception cref="ProgramFailedException">The program did what ends a process.</exception>
    /// <exception cref="TimeoutException">
    /// A thread of the program computes and makes no system call, and .NET cannot stop it. It goes on, and keeps the program's memory.
    /// </exception>
    public Task<int> StopAsync()
    {
        lock (_lock)
        {
            return _stopping ??= StopAndWaitAsync();
        }
    }

    private async Task<int> StopAndWaitAsync()
    {
        SendSignal(_stopSignal);
        if (!await EndsWithinAsync(_stopTimeout).ConfigureAwait(false))
        {
            SendSignal(ProgramSignal.Kill);
            if (!await EndsWithinAsync(_killTimeout).ConfigureAwait(false))
            {
                throw new TimeoutException(
                    $"The program {Name} cannot be stopped: it makes no system call, or is in one that nothing ends. It goes on, and keeps its memory until it makes one.");
            }
        }

        return await Completion.ConfigureAwait(false);
    }

    private async Task<bool> EndsWithinAsync(TimeSpan time)
    {
        await ((Task)Completion).WaitAsync(time).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        return Completion.IsCompleted;
    }

    /// <summary>Stops the program, and waits until it has ended or cannot be: how it ended is <see cref="Completion"/>'s to say.</summary>
    public async ValueTask DisposeAsync() => await ((Task)StopAsync()).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);

    private void End(int exitCode, Exception? error)
    {
        if (error is null)
        {
            _completion.SetResult(exitCode);
        }
        else
        {
            _completion.SetException(new ProgramFailedException(_host.NameOfLatest ?? Name, error));
        }

        // (who waits for it to listen waits no longer)
        _network?.HasChanged();
    }
}

/// <summary>
/// A program could not go on: it read or wrote where there is no memory, divided by zero or called what is not there, or a stream that
/// it was given has failed, for which C knows no error.
/// </summary>
public sealed class ProgramFailedException : Exception
{
    internal ProgramFailedException(string name, Exception error)
        : base($"The program {name} failed: {error.Message}", error) => ProgramName = name;

    /// <summary>The program's name, which is another one than that of the program that was started where it has taken its place (<c>execve</c>).</summary>
    public string ProgramName { get; }
}
