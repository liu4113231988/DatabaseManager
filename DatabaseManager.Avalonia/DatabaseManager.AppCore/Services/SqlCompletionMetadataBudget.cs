namespace DatabaseManager.AppCore.Services;

/// <summary>Process-wide catalog budget. An uncooperative provider retains its
/// slot until it settles, while the caller stops waiting immediately.</summary>
public sealed class SqlCompletionMetadataBudget
{
    public static SqlCompletionMetadataBudget Shared { get; } = new(4, 32, TimeSpan.FromSeconds(12));
    private readonly SemaphoreSlim _gate;
    private readonly int _capacity;
    private readonly TimeSpan _timeout;
    private int _outstanding;

    public SqlCompletionMetadataBudget(int parallelism,int capacity,TimeSpan timeout)
    {
        if(parallelism<1||capacity<parallelism||timeout<=TimeSpan.Zero)throw new ArgumentOutOfRangeException();
        _gate=new SemaphoreSlim(parallelism);_capacity=capacity;_timeout=timeout;
    }

    public async Task<T> ReadAsync<T>(Func<CancellationToken,Task<T>> read,CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if(Interlocked.Increment(ref _outstanding)>_capacity)
        {
            Interlocked.Decrement(ref _outstanding);
            throw new InvalidOperationException("SQL completion metadata queue is full.");
        }
        var deadline=CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(_timeout);
        var token=deadline.Token;
        var worker=RunAsync(read,token);
        try{return await worker.WaitAsync(token);}
        catch(OperationCanceledException)
        {
            _=worker.ContinueWith(static t=>_=t.Exception,CancellationToken.None,
                TaskContinuationOptions.OnlyOnFaulted|TaskContinuationOptions.ExecuteSynchronously,TaskScheduler.Default);
            throw;
        }
        finally
        {
            if(worker.IsCompleted)deadline.Dispose();
            else _=worker.ContinueWith(_=>deadline.Dispose(),CancellationToken.None,
                TaskContinuationOptions.ExecuteSynchronously,TaskScheduler.Default);
        }
    }

    private async Task<T> RunAsync<T>(Func<CancellationToken,Task<T>> read,CancellationToken token)
    {
        bool entered=false;
        try
        {
            await _gate.WaitAsync(token).ConfigureAwait(false);entered=true;
            var result=await Task.Run(()=>read(token),token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            return result;
        }
        finally
        {
            if(entered)_gate.Release();
            Interlocked.Decrement(ref _outstanding);
        }
    }
}
