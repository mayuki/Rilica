using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Net;
using System.Net.Sockets;
using System.Runtime.CompilerServices;

namespace Rilica.LinuxSyscalls;

/// <summary>
/// A network inside of the application, for the programs that it runs (<see cref="ProgramOptions.Network"/>). What such a
/// program listens at (<c>localhost:80</c>) is no port of the operating system's: the application connects to it by
/// <see cref="ConnectAsync"/>, and other programs with the same network by the addresses of this machine, as if they were
/// alone on it.
/// </summary>
/// <remarks>
/// <para>
/// It has the connections of TCP. The addresses of this machine (<c>127.0.0.1</c>, <c>::1</c>, <c>localhost</c>) are the
/// network's alone: a program does not reach by them what else listens there, but for <see cref="SystemPorts"/>. To
/// any other address it connects over the operating system, as far as <see cref="ProgramOptions.HasNetwork"/> lets it.
/// </para>
/// <para>Several programs may have the same network, and one may be run after another. There is nothing to give back.</para>
/// </remarks>
public sealed class ProgramNetwork
{
    // (as Linux has it, net.ipv4.ip_local_port_range)
    private const int FirstOwnPort = 32768, LastOwnPort = 60999;

    /// <summary>All that is bound to an address, what was asked last at the end.</summary>
    private readonly List<NetworkPlace> _places = [];
    private readonly HashSet<int> _systemPorts = [];
    private int _lastPort = LastOwnPort;

    /// <summary>Ends when somebody begins to listen or a program ends, and is another one then.</summary>
    private TaskCompletionSource _hasChanged = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public ProgramNetwork() => Ends = new EmulatedDescriptors(null, this);

    /// <summary>
    /// The ports of this machine that are the operating system's as they would be without this network, and none unless they
    /// are named here: a program that listens at one is reached from outside of the application, and one that connects to
    /// one reaches what listens there in the system.
    /// </summary>
    public IReadOnlyCollection<int> SystemPorts
    {
        get => _systemPorts;
        init
        {
            ArgumentNullException.ThrowIfNull(value);
            foreach (int port in value)
            {
                ThrowIfNoPort(port, nameof(value));
            }

            _systemPorts = [.. value];
        }
    }

    /// <summary>
    /// The lock of all that is in this network: of the descriptors of each program that has it, since what one does with an end
    /// of a connection another one waits for.
    /// </summary>
    internal Lock Lock { get; } = new();

    /// <summary>What the application has its ends of connections of.</summary>
    internal EmulatedDescriptors Ends { get; }

    // ---- For the application ----

    /// <summary>
    /// Connects to whoever listens at a port, a program or the application itself, and waits until somebody does. It can be the
    /// whole of a <see cref="System.Net.Http.SocketsHttpHandler.ConnectCallback"/>.
    /// </summary>
    /// <param name="cancellationToken">Ends the wait for somebody who listens.</param>
    /// <returns>
    /// The connection. To dispose it closes the connection; the other side finds an error then, if there is something that it has sent
    /// and nobody has read.
    /// </returns>
    /// <exception cref="SocketException">
    /// The port is one of <see cref="SystemPorts"/>, and the system could not connect to it; or 4,096 have connected there whom
    /// nobody has taken yet.
    /// </exception>
    public ValueTask<Stream> ConnectAsync(int port, CancellationToken cancellationToken = default) => ConnectAsync(port, null, cancellationToken);

    /// <summary>Waits until a program, or the application itself, listens at a port: from then on programs can connect to it.</summary>
    public async Task WaitForListenerAsync(int port, CancellationToken cancellationToken = default) =>
        await FindListenerAsync(port, null, cancellationToken).ConfigureAwait(false);

    /// <summary>
    /// Has the application listen at a port of this network: programs connect to it at any address of this machine
    /// (<c>localhost</c>), and the application takes the connections (<see cref="ProgramListener.AcceptAsync"/>).
    /// </summary>
    /// <param name="port">The port, or 0 for one that nobody has (<see cref="ProgramListener.Port"/>).</param>
    /// <exception cref="SocketException">Somebody has the port (<see cref="SocketError.AddressAlreadyInUse"/>).</exception>
    /// <exception cref="ArgumentException">The port is one of <see cref="SystemPorts"/>: what is to be there is to listen in the system.</exception>
    public ProgramListener Listen(int port)
    {
        if (port != 0)
        {
            ThrowIfNoPort(port);
        }

        if (_systemPorts.Contains(port))
        {
            throw new ArgumentException($"The port {port} is one of {nameof(SystemPorts)}: a program finds there what listens in the system.", nameof(port));
        }

        return new ProgramListener(this, port);
    }

    /// <param name="program">The program that is to listen there, or null for anybody.</param>
    internal async ValueTask<Stream> ConnectAsync(int port, RunningProgram? program, CancellationToken cancellationToken)
    {
        while (true)
        {
            var place = await FindListenerAsync(port, program, cancellationToken).ConfigureAwait(false);
            if (place.IsOfSystem)
            {
                return await ConnectToSystemAsync(place.Address.Reached.ToEndPoint(), cancellationToken).ConfigureAwait(false);
            }

            // (it may have left off by now)
            if (Ends.TryConnect(place) is { } stream)
            {
                return stream;
            }
        }
    }

    internal async Task<NetworkPlace> FindListenerAsync(int port, RunningProgram? program, CancellationToken cancellationToken)
    {
        ThrowIfNoPort(port);
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Task hasChanged;
            lock (Lock)
            {
                if (FindListener(place => place.Address.Port == port && (program is null || place.Ends == program.Descriptors)) is { } place)
                {
                    return place;
                }

                if (program is { Completion.IsCompleted: true })
                {
                    throw new SocketException((int)SocketError.ConnectionRefused, $"The program {program.Name} has ended, and does not listen at port {port}.");
                }

                hasChanged = _hasChanged.Task;
            }

            await hasChanged.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>Has all who wait for somebody to listen look again: somebody does, or a program has ended.</summary>
    internal void HasChanged()
    {
        lock (Lock)
        {
            var hasChanged = _hasChanged;
            _hasChanged = new(TaskCreationOptions.RunContinuationsAsynchronously);
            hasChanged.SetResult();
        }
    }

    private static async Task<Stream> ConnectToSystemAsync(IPEndPoint address, CancellationToken cancellationToken)
    {
        var socket = new Socket(address.AddressFamily, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
        try
        {
            await socket.ConnectAsync(address, cancellationToken).ConfigureAwait(false);
            return new NetworkStream(socket, ownsSocket: true);
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }

    private static void ThrowIfNoPort(int port, [CallerArgumentExpression(nameof(port))] string? name = null)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(port, 1, name);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(port, ushort.MaxValue, name);
    }

    // ---- For the sockets, all with the lock ----

    /// <summary>Whether a port is one of <see cref="SystemPorts"/>.</summary>
    internal bool IsOfSystem(int port) => _systemPorts.Contains(port);

    /// <summary>Has a place be somebody's, and chooses a port for one that has none.</summary>
    /// <returns>Whether it can be: false where somebody else has the address.</returns>
    internal bool TryAdd(NetworkPlace place)
    {
        Debug.Assert(Lock.IsHeldByCurrentThread);
        if (place.Address.Port == 0)
        {
            place.Address = place.Address with { Port = ChoosePort() };
        }

        if (_places.Exists(other => other.KeepsAway(place)))
        {
            return false;
        }

        _places.Add(place);
        return true;
    }

    /// <summary>Has connections come to a place: false where another one takes them.</summary>
    internal bool TryListen(NetworkPlace place)
    {
        Debug.Assert(Lock.IsHeldByCurrentThread);
        if (_places.Exists(other => other != place && other.IsListening && other.KeepsAway(place)))
        {
            return false;
        }

        place.IsListening = true;
        HasChanged();
        return true;
    }

    internal void Remove(NetworkPlace place)
    {
        Debug.Assert(Lock.IsHeldByCurrentThread);
        place.IsListening = false;
        _places.Remove(place);
    }

    /// <summary>Who takes the connections to an address: whoever has just that one, before one who takes those to any.</summary>
    internal bool TryFind(NetworkAddress address, [NotNullWhen(true)] out NetworkPlace? found)
    {
        Debug.Assert(Lock.IsHeldByCurrentThread);
        address = address.Reached;
        found = FindListener(place => place.Address == address) ?? (address.IsLoopback ? FindListener(place => place.Takes(address)) : null);
        return found is not null;
    }

    /// <summary>The first of those that listen, and one that has room for a connection where there is one.</summary>
    private NetworkPlace? FindListener(Predicate<NetworkPlace> takes) =>
        _places.Find(place => place.IsListening && !place.IsFull && takes(place)) ?? _places.Find(place => place.IsListening && takes(place));

    /// <summary>Has the next connection go to another one of those who share a place's address (<c>SO_REUSEPORT</c>).</summary>
    internal void EndTurn(NetworkPlace place)
    {
        Debug.Assert(Lock.IsHeldByCurrentThread);
        if (place.IsShared)
        {
            _places.Remove(place);
            _places.Add(place);
        }
    }

    /// <summary>A port that nobody is bound to, for one who does not say which.</summary>
    internal ushort ChoosePort()
    {
        Debug.Assert(Lock.IsHeldByCurrentThread);
        for (int i = FirstOwnPort; i <= LastOwnPort; i++)
        {
            _lastPort = _lastPort == LastOwnPort ? FirstOwnPort : _lastPort + 1;
            if (!_systemPorts.Contains(_lastPort) && !_places.Exists(place => place.Address.Port == _lastPort))
            {
                break;
            }
        }

        return (ushort)_lastPort;
    }
}

/// <summary>An address of a <see cref="ProgramNetwork"/> that a socket is bound to. All of it is used with the network's lock.</summary>
/// <param name="ends">What the connections are taken with that come here.</param>
/// <param name="hasArrived">Is told of each connection that has come.</param>
internal sealed class NetworkPlace(EmulatedDescriptors ends, Action hasArrived)
{
    public EmulatedDescriptors Ends => ends;
    public Action HasArrived => hasArrived;

    public required NetworkAddress Address { get; set; }

    /// <summary>Whether it is for IPv6 alone, though it takes what comes to any address (<c>IPV6_V6ONLY</c>).</summary>
    public bool IsInternet6Only { get; init; }

    /// <summary>Whether others may have the same address who say so too (<c>SO_REUSEPORT</c>).</summary>
    public bool IsShared { get; init; }

    /// <summary>Whether others may have the same address who say so too, as long as nobody listens there (<c>SO_REUSEADDR</c>).</summary>
    public bool IsReused { get; init; }

    public bool IsListening { get; set; }

    /// <summary>Whether the operating system takes the connections (<see cref="ProgramNetwork.SystemPorts"/>).</summary>
    public bool IsOfSystem { get; init; }

    /// <summary>
    /// The connections that nobody has taken yet. Whoever connects is not kept waiting for a server that has said how many may
    /// (<c>listen</c>).
    /// </summary>
    public Queue<NetworkArrival> Arrivals { get; } = [];

    /// <summary>
    /// Whether no more are to come until some are taken: as many wait as Linux has wait at most (<c>net.core.somaxconn</c>). Each may
    /// have sent something, which is kept also when it is closed.
    /// </summary>
    public bool IsFull => Arrivals.Count >= 4096;

    /// <summary>Whether what goes to an address of this machine comes here.</summary>
    public bool Takes(NetworkAddress address) => Address.Port == address.Port
        && (Address == address || (Address.IsAny && (Address.IsInternet == address.IsInternet || (address.IsInternet && !IsInternet6Only))));

    /// <summary>Whether another one cannot have its address because of this one.</summary>
    public bool KeepsAway(NetworkPlace other) => (Takes(other.Address) || other.Takes(Address))
        && !(IsShared && other.IsShared) && !(IsReused && other.IsReused && !IsListening);
}

/// <summary>A connection that has come to a <see cref="NetworkPlace"/>.</summary>
/// <param name="End">The end of whoever takes it.</param>
internal readonly record struct NetworkArrival(HostDescriptor End, NetworkAddress From, NetworkAddress To);

/// <summary>What the application listens at in a <see cref="ProgramNetwork"/>. To dispose it closes the connections that were not taken.</summary>
public sealed class ProgramListener : IDisposable
{
    private readonly ProgramNetwork _network;
    private readonly NetworkPlace _place;
    private TaskCompletionSource _hasChanged = new(TaskCreationOptions.RunContinuationsAsynchronously);

    internal ProgramListener(ProgramNetwork network, int port)
    {
        _network = network;
        _place = new(network.Ends, HasChanged) { Address = NetworkAddress.AnyOf(isInternet: false, (ushort)port) };
        lock (network.Lock)
        {
            if (!network.TryAdd(_place))
            {
                throw new SocketException((int)SocketError.AddressAlreadyInUse);
            }

            network.TryListen(_place);
        }
    }

    /// <summary>The port that programs connect to.</summary>
    public int Port => _place.Address.Port;

    /// <summary>Waits for a program to connect.</summary>
    /// <returns>The connection. To dispose it closes the connection.</returns>
    /// <exception cref="ObjectDisposedException">The listener was disposed, maybe as this waited.</exception>
    public async ValueTask<Stream> AcceptAsync(CancellationToken cancellationToken = default)
    {
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Task hasChanged;
            lock (_network.Lock)
            {
                ObjectDisposedException.ThrowIf(!_place.IsListening, this);
                if (_place.Arrivals.TryDequeue(out var arrival))
                {
                    return EmulatedDescriptors.StreamOf(arrival.End);
                }

                hasChanged = _hasChanged.Task;
            }

            await hasChanged.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    private void HasChanged()
    {
        var hasChanged = _hasChanged;
        _hasChanged = new(TaskCreationOptions.RunContinuationsAsynchronously);
        hasChanged.SetResult();
    }

    public void Dispose()
    {
        lock (_network.Lock)
        {
            if (!_place.IsListening)
            {
                return;
            }

            _network.Remove(_place);
            while (_place.Arrivals.TryDequeue(out var arrival))
            {
                arrival.End.Close();
            }

            HasChanged();
        }
    }
}
