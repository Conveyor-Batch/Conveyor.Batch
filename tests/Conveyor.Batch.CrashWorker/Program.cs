using System.Diagnostics;
using Conveyor.Batch.CrashWorker;
using Microsoft.EntityFrameworkCore;

// Usage: CrashWorker <npgsql|sqlserver> <connection string> <output directory> [<crash point>]
// Exits 0 if the job completed and 3 if the launch was refused. At the crash point it kills itself,
// so no finally block, lock release, or final status update runs.
Action<DbContextOptionsBuilder> configureDb = args[0] switch
{
    "npgsql" => db => db.UseNpgsql(args[1]),
    "sqlserver" => db => db.UseSqlServer(args[1]),
    _ => throw new ArgumentException($"Unknown provider '{args[0]}'.")
};

var plan = new CrashPlan(args.ElementAtOrDefault(3), () =>
{
    Process.GetCurrentProcess().Kill();
    return Task.Delay(Timeout.Infinite);
});

try
{
    var execution = await CrashTestJob.LaunchAsync(configureDb, plan, withLock: true, outputDirectory: args[2]);
    Console.WriteLine(execution.Status);
    return execution.Status == Conveyor.Batch.Core.Job.BatchStatus.Completed ? 0 : 1;
}
catch (InvalidOperationException ex)
{
    Console.WriteLine(ex.Message);
    return 3;
}
