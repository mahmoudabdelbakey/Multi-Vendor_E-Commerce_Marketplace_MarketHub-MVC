using MarketHub.BLL.Common;
using MarketHub.BLL.Interfaces;
using MarketHub.BLL.Models;
using MarketHub.BLL.Options;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Stripe;
using Stripe.Checkout;

namespace MarketHub.BLL.Services;

/// <summary>TASK-49: creates and expires Stripe Checkout Sessions from saved order data.</summary>
public sealed class StripePaymentService : IPaymentService
{
    private const int MinimumExpiryMinutes = 30;
    private const int MaximumExpiryMinutes = 24 * 60;

    private readonly StripeOptions _options;
    private readonly ILogger<StripePaymentService> _logger;

    public StripePaymentService(IOptions<StripeOptions> options, ILogger<StripePaymentService> logger)
    {
        _options = options.Value;
        _logger = logger;
    }

    public async Task<PaymentSessionResult> CreateCheckoutSessionAsync(
        PaymentSessionRequest request, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        EnsureConfigured();

        if (request.OrderId <= 0 || string.IsNullOrWhiteSpace(request.OrderNumber))
            throw new ArgumentException("A valid saved order is required.", nameof(request));
        if (!string.Equals(request.Currency, "USD", StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("The current checkout supports USD orders only.", nameof(request));
        if (!IsAbsoluteHttpUrl(request.SuccessUrl) || !IsAbsoluteHttpUrl(request.CancelUrl))
            throw new ArgumentException("Stripe success and cancel URLs must be absolute HTTP(S) URLs.", nameof(request));
        if (request.Lines is null || request.Lines.Count == 0)
            throw new ArgumentException("At least one saved order line is required.", nameof(request));

        var lineItems = request.Lines.Select(line =>
        {
            if (string.IsNullOrWhiteSpace(line.Name) || line.Quantity <= 0 || line.UnitPrice <= 0)
                throw new ArgumentException("Order lines must have a name, positive quantity, and positive price.", nameof(request));

            var minorAmount = line.UnitPrice * 100m;
            if (minorAmount != decimal.Truncate(minorAmount))
                throw new ArgumentException("USD order line prices must have no more than two decimal places.", nameof(request));

            return new SessionLineItemOptions
            {
                Quantity = line.Quantity,
                PriceData = new SessionLineItemPriceDataOptions
                {
                    Currency = "usd",
                    UnitAmount = checked((long)minorAmount),
                    ProductData = new SessionLineItemPriceDataProductDataOptions { Name = line.Name }
                }
            };
        }).ToList();

        var expiryMinutes = Math.Clamp(_options.CheckoutExpiryMinutes, MinimumExpiryMinutes, MaximumExpiryMinutes);
        var orderId = request.OrderId.ToString(System.Globalization.CultureInfo.InvariantCulture);
        var sessionOptions = new SessionCreateOptions
        {
            Mode = "payment",
            SuccessUrl = request.SuccessUrl,
            CancelUrl = request.CancelUrl,
            ClientReferenceId = orderId,
            CustomerEmail = string.IsNullOrWhiteSpace(request.CustomerEmail) ? null : request.CustomerEmail,
            ExpiresAt = DateTime.UtcNow.AddMinutes(expiryMinutes),
            Metadata = new Dictionary<string, string>
            {
                ["orderId"] = orderId,
                ["orderNumber"] = request.OrderNumber
            },
            LineItems = lineItems
        };

        var requestOptions = new RequestOptions
        {
            ApiKey = _options.SecretKey,
            // A retry for the same saved order resolves to the same Checkout Session.
            IdempotencyKey = $"markethub-checkout-{orderId}"
        };

        var session = await new SessionService().CreateAsync(sessionOptions, requestOptions, ct);
        if (string.IsNullOrWhiteSpace(session.Id)
            || !Uri.TryCreate(session.Url, UriKind.Absolute, out var checkoutUri)
            || checkoutUri.Scheme != Uri.UriSchemeHttps
            || checkoutUri.Host != "checkout.stripe.com")
        {
            _logger.LogError("Stripe returned an invalid Checkout Session URL for order {OrderId}.", request.OrderId);
            throw new StripeException("Stripe did not return a valid hosted Checkout URL.");
        }

        _logger.LogInformation("Stripe checkout session {SessionId} created for order {OrderId}.", session.Id, request.OrderId);
        return new PaymentSessionResult(session.Id, session.Url);
    }

    public async Task<Result> ExpireSessionAsync(string sessionId, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(sessionId))
            return Result.Ok();

        try
        {
            EnsureConfigured();
            var service = new SessionService();
            var requestOptions = new RequestOptions { ApiKey = _options.SecretKey };
            var current = await service.GetAsync(sessionId, requestOptions: requestOptions, cancellationToken: ct);

            if (string.Equals(current.Status, "expired", StringComparison.OrdinalIgnoreCase))
                return Result.Ok("Session was already expired.");
            if (!string.Equals(current.Status, "open", StringComparison.OrdinalIgnoreCase))
                return Result.Fail("The payment session is already complete and cannot be cancelled.");

            await service.ExpireAsync(sessionId, options: null, requestOptions: requestOptions, cancellationToken: ct);
            _logger.LogInformation("Stripe checkout session {SessionId} expired.", sessionId);
            return Result.Ok("Session expired.");
        }
        catch (StripeException ex) when (ex.StripeError?.Code == "resource_missing")
        {
            return Result.Ok("Session no longer exists.");
        }
        catch (StripeException ex)
        {
            // The session may expire between retrieval and the expire request. Re-read before failing
            // so a concurrent expiry does not strand a pending order and its stock reservation.
            try
            {
                var current = await new SessionService().GetAsync(
                    sessionId,
                    requestOptions: new RequestOptions { ApiKey = _options.SecretKey },
                    cancellationToken: ct);
                if (string.Equals(current.Status, "expired", StringComparison.OrdinalIgnoreCase))
                    return Result.Ok("Session expired while cancellation was in progress.");
            }
            catch (StripeException readEx) when (readEx.StripeError?.Code == "resource_missing")
            {
                return Result.Ok("Session no longer exists.");
            }
            catch (Exception readEx) when (readEx is not OperationCanceledException)
            {
                _logger.LogWarning(readEx, "Could not verify Stripe session {SessionId} state.", sessionId);
            }

            _logger.LogWarning(ex, "Could not expire Stripe checkout session {SessionId}.", sessionId);
            return Result.Fail("The payment session could not be closed.");
        }
    }

    private void EnsureConfigured()
    {
        if (string.IsNullOrWhiteSpace(_options.SecretKey))
            throw new InvalidOperationException("Stripe:SecretKey is not configured.");
        if (!_options.SecretKey.StartsWith("sk_test_", StringComparison.Ordinal)
            && !_options.SecretKey.StartsWith("rk_test_", StringComparison.Ordinal))
            throw new InvalidOperationException("This project only accepts Stripe test-mode secret keys.");
    }

    private static bool IsAbsoluteHttpUrl(string? value) =>
        Uri.TryCreate(value, UriKind.Absolute, out var uri)
        && (uri.Scheme == Uri.UriSchemeHttps || uri.Scheme == Uri.UriSchemeHttp)
        && !string.IsNullOrWhiteSpace(uri.Host);
}
