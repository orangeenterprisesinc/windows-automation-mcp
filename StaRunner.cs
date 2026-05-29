using System.Collections.Concurrent;

namespace WindowsAutomationMCP;

/// <summary>
/// Executes delegates on a dedicated STA thread, required by UI Automation COM APIs.
/// </summary>
public sealed class StaRunner : IDisposable
{
    private readonly Thread _thread;
    private readonly BlockingCollection<WorkItem> _queue = new();

    public StaRunner()
    {
        _thread = new Thread(Loop) { IsBackground = true, Name = "STA-UIAutomation" };
        _thread.SetApartmentState(ApartmentState.STA);
        _thread.Start();
    }

    private void Loop()
    {
        foreach (var item in _queue.GetConsumingEnumerable())
            item.Execute();
    }

    public Task<T> RunAsync<T>(Func<T> func)
    {
        var tcs = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        _queue.Add(new WorkItem<T>(func, tcs));
        return tcs.Task;
    }

    public Task RunAsync(Action action) =>
        RunAsync<int>(() => { action(); return 0; });

    public void Dispose()
    {
        _queue.CompleteAdding();
        _thread.Join(TimeSpan.FromSeconds(5));
    }

    abstract class WorkItem
    {
        public abstract void Execute();
    }

    sealed class WorkItem<T>(Func<T> func, TaskCompletionSource<T> tcs) : WorkItem
    {
        public override void Execute()
        {
            try { tcs.SetResult(func()); }
            catch (Exception ex) { tcs.SetException(ex); }
        }
    }
}
