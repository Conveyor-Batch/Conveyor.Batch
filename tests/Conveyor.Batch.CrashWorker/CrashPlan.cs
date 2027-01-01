namespace Conveyor.Batch.CrashWorker;

/// <summary>
/// Names every point a job passes through, such as <c>after write second#2</c>, and runs
/// <paramref name="crash"/> at the one called <paramref name="crashPoint"/>.
/// </summary>
public sealed class CrashPlan(string? crashPoint = null, Func<Task>? crash = null)
{
    private readonly Dictionary<string, int> _hits = [];

    /// <summary>Every point passed so far, in order.</summary>
    public List<string> Points { get; } = [];

    public Task HitAsync(string name)
    {
        string point;
        lock (_hits)
        {
            _hits[name] = _hits.GetValueOrDefault(name) + 1;
            point = $"{name}#{_hits[name]}";
            Points.Add(point);
        }

        return point == crashPoint ? crash!() : Task.CompletedTask;
    }

    public async Task<T> AroundAsync<T>(string name, Func<Task<T>> call)
    {
        await HitAsync($"before {name}");
        var result = await call();
        await HitAsync($"after {name}");
        return result;
    }

    public Task AroundAsync(string name, Func<Task> call) =>
        AroundAsync(name, async () => { await call(); return true; });
}
