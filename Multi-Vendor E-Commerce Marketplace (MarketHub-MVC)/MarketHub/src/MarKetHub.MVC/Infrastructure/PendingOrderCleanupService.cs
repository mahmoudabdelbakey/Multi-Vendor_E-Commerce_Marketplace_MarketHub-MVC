using MarketHub.BLL.Interfaces;
using MarketHub.BLL.Options;
using Microsoft.Extensions.Options;

namespace MarketHub.MVC.Infrastructure;

/// <summary>
/// TASK-42: Runs every 10 minutes to expire abandoned PendingPayment orders past the checkout expiry window
/// and release their reserved stock through the idempotent IOrderService cleanup path.
/// </summary>
public sealed class PendingOrderCleanupService : BackgroundService
{
    private static readonly TimeSpan CleanupInterval = TimeSpan.FromMinutes(10);
    private static readonly TimeSpan ExpiryMargin = TimeSpan.FromMinutes(5);

    private readonly IServiceScopeFactory _scopeFactory;
    private readonly IOptions<StripeOptions> _stripeOptions;
    private readonly ILogger<PendingOrderCleanupService> _logger;

    public PendingOrderCleanupService(
        IServiceScopeFactory scopeFactory,
        IOptions<StripeOptions> stripeOptions,
        ILogger<PendingOrderCleanupService> logger)
    {
        _scopeFactory = scopeFactory;
        _stripeOptions = stripeOptions;
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(CleanupInterval);

        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            await RunCleanupOnceAsync(stoppingToken);
        }
    }

    internal async Task RunCleanupOnceAsync(CancellationToken ct)
    {
        try
        {
            var expiryMinutes = _stripeOptions.Value.CheckoutExpiryMinutes;
            if (expiryMinutes <= 0)
            {
                expiryMinutes = 30;
            }

            var staleAfter = TimeSpan.FromMinutes(expiryMinutes) + ExpiryMargin;

            using var scope = _scopeFactory.CreateScope();
            var orderService = scope.ServiceProvider.GetRequiredService<IOrderService>();
            var expiredCount = await orderService.ExpireStalePendingOrdersAsync(staleAfter, ct);

            if (expiredCount > 0)
            {
                _logger.LogInformation("Expired {ExpiredCount} stale pending order(s) and released stock.", expiredCount);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // Host is shutting down.
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Pending order cleanup iteration failed.");
        }
    }
}
