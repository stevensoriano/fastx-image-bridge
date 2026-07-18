using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;

namespace FastXImageBridge.UI;

internal sealed class SingleInstanceGuard : IDisposable
{
    private readonly Mutex mutex;
    private bool disposed;

    private SingleInstanceGuard(Mutex mutex)
    {
        this.mutex = mutex;
    }

    internal static SingleInstanceGuard? TryAcquireCurrentUser()
    {
        string identity = WindowsIdentity.GetCurrent().User?.Value
            ?? Environment.UserName;
        return TryAcquire(identity);
    }

    internal static SingleInstanceGuard? TryAcquire(string identity)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(identity);
        string digest = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(identity)));
        string name = $@"Local\FastXImageBridge-{digest[..24]}";
        var mutex = new Mutex(initiallyOwned: true, name, out bool createdNew);
        if (!createdNew)
        {
            mutex.Dispose();
            return null;
        }

        return new SingleInstanceGuard(mutex);
    }

    public void Dispose()
    {
        if (disposed)
        {
            return;
        }

        disposed = true;
        mutex.ReleaseMutex();
        mutex.Dispose();
    }
}

internal sealed class ApplicationLifecycle
{
    private readonly object gate = new();
    private readonly Func<Task> stopController;
    private readonly IReadOnlyList<IDisposable> resources;
    private readonly Action releaseMutex;
    private readonly SynchronizationContext? cleanupContext;
    private readonly int ownerThreadId;
    private readonly TaskCompletionSource shutdownCompletion = new(
        TaskCreationOptions.RunContinuationsAsynchronously);
    private Task<List<Exception>?>? stopTask;
    private bool cleanupScheduled;
    private int cleanupClaimed;

    internal ApplicationLifecycle(
        Func<Task> stopController,
        IReadOnlyList<IDisposable> resources,
        Action releaseMutex,
        SynchronizationContext? cleanupContext = null)
    {
        ArgumentNullException.ThrowIfNull(stopController);
        ArgumentNullException.ThrowIfNull(resources);
        ArgumentNullException.ThrowIfNull(releaseMutex);
        this.stopController = stopController;
        this.resources = resources;
        this.releaseMutex = releaseMutex;
        this.cleanupContext = cleanupContext;
        ownerThreadId = Environment.CurrentManagedThreadId;
    }

    internal Task ShutdownAsync()
    {
        _ = EnsureStopAndScheduleCleanup();
        return shutdownCompletion.Task;
    }

    internal void ShutdownOnOwnerThread()
    {
        if (Environment.CurrentManagedThreadId != ownerThreadId)
        {
            throw new InvalidOperationException("Host shutdown must run on the lifecycle owner thread.");
        }

        Task<List<Exception>?> stopping = EnsureStopAndScheduleCleanup();
        List<Exception>? failures = stopping.GetAwaiter().GetResult();
        TryCompleteCleanup(failures);
        shutdownCompletion.Task.GetAwaiter().GetResult();
    }

    private Task<List<Exception>?> EnsureStopAndScheduleCleanup()
    {
        Task<List<Exception>?> stopping;
        bool schedule;
        lock (gate)
        {
            stopTask ??= StopControllerAndCaptureFailuresAsync();
            stopping = stopTask;
            schedule = !cleanupScheduled;
            cleanupScheduled = true;
        }

        if (schedule)
        {
            _ = ScheduleCleanupAsync(stopping);
        }

        return stopping;
    }

    private async Task<List<Exception>?> StopControllerAndCaptureFailuresAsync()
    {
        try
        {
            await stopController().ConfigureAwait(false);
            return null;
        }
        catch (Exception exception)
        {
            return [exception];
        }
    }

    private async Task ScheduleCleanupAsync(Task<List<Exception>?> stopping)
    {
        List<Exception>? failures = await stopping.ConfigureAwait(false);
        if (cleanupContext is null)
        {
            TryCompleteCleanup(failures);
            return;
        }

        try
        {
            cleanupContext.Post(_ => TryCompleteCleanup(failures), null);
        }
        catch (Exception exception)
        {
            shutdownCompletion.TrySetException(exception);
        }
    }

    private void TryCompleteCleanup(List<Exception>? failures)
    {
        if (Interlocked.CompareExchange(ref cleanupClaimed, 1, 0) != 0)
        {
            return;
        }

        DisposeResources(ref failures);
        if (failures is null)
        {
            shutdownCompletion.TrySetResult();
        }
        else
        {
            shutdownCompletion.TrySetException(new AggregateException(failures));
        }
    }

    private void DisposeResources(ref List<Exception>? failures)
    {
        foreach (IDisposable resource in resources)
        {
            try
            {
                resource.Dispose();
            }
            catch (Exception exception)
            {
                (failures ??= []).Add(exception);
            }
        }

        try
        {
            releaseMutex();
        }
        catch (Exception exception)
        {
            (failures ??= []).Add(exception);
        }
    }
}
