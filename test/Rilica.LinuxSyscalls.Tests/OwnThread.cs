namespace Rilica.LinuxSyscalls.Tests;

/// <summary>
/// Runs what waits, and what a test waits for no longer than some time, on a thread that is made for it. Those of the pool
/// may all be with other tests that wait, and a machine with few processors makes more of them slowly: what is given to the
/// pool then begins after many seconds, or keeps others from beginning.
/// </summary>
internal static class OwnThread
{
    public static Task<T> Run<T>(Func<T> function) =>
        Task.Factory.StartNew(function, TestContext.Current.CancellationToken, TaskCreationOptions.LongRunning, TaskScheduler.Default);

    public static Task Run(Action action) =>
        Task.Factory.StartNew(action, TestContext.Current.CancellationToken, TaskCreationOptions.LongRunning, TaskScheduler.Default);
}
