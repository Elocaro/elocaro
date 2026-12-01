namespace Elocaro.Web.Components.Common;

/// <summary>
/// Runs the loads of a page one after the other. A filter or year that changes while a load is still running starts the next
/// load on the same DbContext (one per circuit), which fails with "a second operation was started on this context".
/// Waiting loads queue up, so the last change decides what the page shows.
/// </summary>
public sealed class LoadLock
{
    private Task tail = Task.CompletedTask;

    /// <summary>Runs <paramref name="load"/> as soon as no other load of this lock is running.</summary>
    public async Task RunAsync(Func<Task> load)
    {
        ArgumentNullException.ThrowIfNull(load);
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var previous = Interlocked.Exchange(ref tail, done.Task);
        await previous;
        try
        {
            await load();
        }
        finally
        {
            done.SetResult();
        }
    }
}
