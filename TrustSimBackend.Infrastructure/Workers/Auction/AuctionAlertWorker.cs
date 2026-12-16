using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using TrustSimBackend.Application.Common.Models;
using TrustSimBackend.Application.Features.Auction.Alerts;
using TrustSimBackend.Infrastructure.Services;

namespace TrustSimBackend.Infrastructure.Workers.Auction;

public class AuctionAlertWorker(
    IServiceScopeFactory scopes,
    IOptions<AuctionAlertSettings> options,
    IOptions<WorkerScheduleSettings> scheduleOptions,
    ILogger<AuctionAlertWorker> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(scheduleOptions.Value.AuctionAlertPollSeconds));
        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            try
            {
                if (!options.Value.Enabled) continue;
                for (var batch = 0; batch < options.Value.BatchesPerTick; batch++)
                {
                    using var scope = scopes.CreateScope();
                    await scope.ServiceProvider.GetRequiredService<AuctionAlertProcessor>().ProcessAsync(stoppingToken, dispatchRealtime: false);
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
            catch (Exception ex) { logger.LogError(ex, "Auction alert worker iteration failed"); }
        }
    }
}

public class AuctionAlertRealtimeWorker(
    IServiceScopeFactory scopes,
    IOptions<AuctionAlertSettings> options,
    IOptions<WorkerScheduleSettings> scheduleOptions,
    ILogger<AuctionAlertRealtimeWorker> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(scheduleOptions.Value.AuctionAlertPollSeconds));
        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            try
            {
                if (!options.Value.Enabled) continue;
                using var scope = scopes.CreateScope();
                await scope.ServiceProvider.GetRequiredService<AuctionAlertProcessor>().DispatchAsync(stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
            catch (Exception ex) { logger.LogError(ex, "Auction alert realtime iteration failed"); }
        }
    }
}
