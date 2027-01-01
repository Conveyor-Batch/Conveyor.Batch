using Conveyor.Batch.Abstractions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Conveyor.Batch.Hosting;

/// <summary>
/// Extension methods for integrating batch jobs with the .NET generic host.
/// </summary>
public static class HostingExtensions
{
    /// <summary>
    /// Registers <typeparamref name="TJob"/> as a transient <see cref="IJob"/> and adds a
    /// <see cref="BatchJobHostedService"/> that runs it on host startup, in its own service scope.
    /// Call it once per job to run several jobs side by side.
    /// </summary>
    /// <typeparam name="TJob">The concrete job type to register and run.</typeparam>
    /// <param name="services">The service collection to add services to.</param>
    /// <returns>The same <see cref="IServiceCollection"/> for chaining.</returns>
    /// <remarks>
    /// Ensure <see cref="ServiceCollectionExtensions.AddConveyorBatch(IServiceCollection, Action{ConveyorBatchOptions})"/> has
    /// been called before this method so that <see cref="IJobLauncher"/> is registered.
    /// </remarks>
    public static IServiceCollection AddBatchJob<TJob>(this IServiceCollection services)
        where TJob : class, IJob => services.AddBatchJob<TJob>(_ => { });

    /// <summary>
    /// Registers <typeparamref name="TJob"/> exactly as
    /// <see cref="AddBatchJob{TJob}(IServiceCollection)"/> does, additionally invoking
    /// <paramref name="configure"/> against the constructed <see cref="BatchJobHostedService"/>
    /// so callers can customize how it stops, e.g.:
    /// <c>services.AddBatchJob&lt;MyJob&gt;(service => service.StopHostWhenJobEnds = true);</c>
    /// </summary>
    /// <typeparam name="TJob">The concrete job type to register and run.</typeparam>
    /// <param name="services">The service collection to add services to.</param>
    /// <param name="configure">Callback invoked with the constructed hosted service instance.</param>
    /// <returns>The same <see cref="IServiceCollection"/> for chaining.</returns>
    /// <remarks>
    /// Ensure <see cref="ServiceCollectionExtensions.AddConveyorBatch(IServiceCollection, Action{ConveyorBatchOptions})"/> has
    /// been called before this method so that <see cref="IJobLauncher"/> is registered.
    /// </remarks>
    public static IServiceCollection AddBatchJob<TJob>(
        this IServiceCollection services,
        Action<BatchJobHostedService> configure)
        where TJob : class, IJob
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configure);

        services.AddTransient<IJob, TJob>();
        services.TryAddTransient<TJob>();
        // Not AddHostedService, which ignores every registration of the same type after the first.
        services.AddSingleton<IHostedService>(sp =>
        {
            var service = new BatchJobHostedService(
                sp.GetRequiredService<IServiceScopeFactory>(),
                typeof(TJob),
                sp.GetRequiredService<IHostApplicationLifetime>(),
                sp.GetService<ILogger<BatchJobHostedService>>());
            configure(service);
            return service;
        });

        return services;
    }
}
