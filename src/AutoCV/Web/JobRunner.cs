using System.Collections.Concurrent;

namespace AutoCV.Web;

/// <summary>Kører ét baggrundsjob ad gangen (find/berig/skriv/send) og samler log-linjer til dashboardet.</summary>
public sealed class JobRunner
{
    private readonly ConcurrentQueue<string> _log = new();
    private CancellationTokenSource? _cts;
    private Task? _task;

    public string? Current { get; private set; }
    public bool IsRunning => _task is { IsCompleted: false };

    public IReadOnlyList<string> Log => _log.ToArray();

    public bool TryStart(string name, Func<Action<string>, CancellationToken, Task> work)
    {
        if (IsRunning) return false;
        _cts = new CancellationTokenSource();
        Current = name;
        Write($"=== {name} startet {DateTime.Now:HH:mm:ss} ===");
        var ct = _cts.Token;
        _task = Task.Run(async () =>
        {
            try { await work(Write, ct); Write($"=== {name} færdig ==="); }
            catch (OperationCanceledException) { Write($"=== {name} stoppet ==="); }
            catch (Exception ex) { Write($"!!! {name} fejlede: {ex.GetType().Name}: {ex.Message}"); }
            finally { Current = null; }
        });
        return true;
    }

    public void Cancel() => _cts?.Cancel();

    private void Write(string line)
    {
        _log.Enqueue($"{DateTime.Now:HH:mm:ss} {line}");
        Console.WriteLine(line);
        while (_log.Count > 800) _log.TryDequeue(out _);
    }
}
