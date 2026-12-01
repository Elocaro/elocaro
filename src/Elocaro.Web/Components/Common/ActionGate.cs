namespace Elocaro.Web.Components.Common;

/// <summary>
/// Lets an action of an interactive page or dialog run only once at a time. Blazor Server releases the renderer at every
/// <c>await</c>, so a second click (double click, Enter plus click) would start the same handler again before the first one
/// has finished: a payment is booked twice, a mail is sent twice, or two parallel calls hit the same DbContext.
/// A page holds one gate (<c>private readonly ActionGate gate = new();</c>), binds its handlers as
/// <c>OnClick="@(() => gate.RunAsync(SaveAsync))"</c> and disables its buttons with <c>Disabled="@gate.Busy"</c>.
/// Wrap the whole handler including a confirmation, so the lock is already in place while the question is open.
/// </summary>
public sealed class ActionGate
{
    /// <summary>True while an action runs; use it for <c>Disabled</c> of the buttons.</summary>
    public bool Busy { get; private set; }

    /// <summary>Runs <paramref name="action"/> unless another action of this gate is running. Returns false when the call was ignored.</summary>
    public async Task<bool> RunAsync(Func<Task> action)
    {
        ArgumentNullException.ThrowIfNull(action);
        if (Busy)
        {
            return false;
        }

        Busy = true;
        try
        {
            await action();
            return true;
        }
        finally
        {
            Busy = false;
        }
    }
}
