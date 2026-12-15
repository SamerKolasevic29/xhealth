using Microsoft.Extensions.DependencyInjection;

namespace XHealth.Api.Workers;

public abstract class PeriodicHandlerWorker<THandler>(
    IServiceScopeFactory scopeFactory,
    ILogger logger,
    TimeSpan interval,
    Func<THandler, CancellationToken, Task> invoke) : BackgroundService
    where THandler : notnull
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(interval);
        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            try
            {
                await using var scope = scopeFactory.CreateAsyncScope();
                await invoke(scope.ServiceProvider.GetRequiredService<THandler>(), stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception exception)
            {
                logger.LogError(exception, "Background handler {HandlerType} failed.", typeof(THandler).Name);
            }
        }
    }
}
