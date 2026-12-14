# Member D Guide: Cart, Checkout, Orders, and Payments

This guide maps Member D's cart, checkout, order, and payment responsibilities to the files in this checkout. Project documentation below describes the implementation; task execution should follow the team's tracker and the user's current request.

## Week 3 tasks

| Task | Goal | Main files |
|---|---|---|
| TASK-49 | Create a Stripe Checkout Session from the saved order and its item snapshots. | `src/MarKetHub.BLL/Services/StripePaymentService.cs`, `src/MarKetHub.BLL/Services/CheckoutService.cs`, `src/MarKetHub.MVC/Infrastructure/Features/OrdersFeature.cs` |
| TASK-50 | Return the customer to order success/cancel pages and display the persisted order state. | `src/MarKetHub.MVC/Controllers/CheckoutController.cs`, `src/MarKetHub.MVC/Views/Checkout/Success.cshtml`, `src/MarKetHub.MVC/Views/Checkout/Cancel.cshtml` |
| TASK-51 | If session creation fails, show a safe error, cancel the pending order, release stock once, and restore the cart where possible. | `src/MarKetHub.BLL/Services/CheckoutService.cs`, `src/MarKetHub.BLL/Services/OrderService.cs` |

Stripe Checkout uses the order ID as its client reference and `orderId` metadata. Line items come from persisted order snapshots, and USD prices are converted to cents. Session creation uses an idempotency key per order. Only the verified Stripe webhook may mark an order paid; the browser return pages only read the current order state.

## Member D task map

| Task | Responsibility | Main files |
|---|---|---|
| TASK-20 | Persist customer cart lines and enforce availability, stock, and quantity rules. | `src/MarKetHub.BLL/Services/CartService.cs`, `src/MarKetHub.MVC/Controllers/CartController.cs` |
| TASK-21 | Cart pages and shared cart quantity badge. | `src/MarKetHub.MVC/Views/Cart/Index.cshtml`, `src/MarKetHub.MVC/ViewComponents/CartCountViewComponent.cs`, `src/MarKetHub.MVC/Views/Shared/Components/CartCount/Default.cshtml` |
| TASK-22 | Reusable add-to-cart form with a safe local return destination. | `src/MarKetHub.MVC/Views/Shared/_AddToCartForm.cshtml`, `src/MarKetHub.MVC/ViewModels/CartViewModels.cs` |
| TASK-23 | Define checkout transaction boundaries and compensation behavior. | `docs/Checkout_Design.md` |
| TASK-39 | Validate the cart, reserve stock, create order/payment snapshots in one database transaction, then request a payment session. | `src/MarKetHub.BLL/Services/CheckoutService.cs` |
| TASK-40 | Capture shipping data and show checkout results. | `src/MarKetHub.MVC/Controllers/CheckoutController.cs`, `src/MarKetHub.MVC/ViewModels/CheckoutViewModels.cs`, `src/MarKetHub.MVC/Views/Checkout/` |
| TASK-41 | Show customer order history/details and allow cancellation of unpaid orders. | `src/MarKetHub.MVC/Controllers/OrdersController.cs`, `src/MarKetHub.MVC/Views/Orders/`, `src/MarKetHub.BLL/Services/OrderService.cs` |
| TASK-42 | Periodically expire stale pending orders and release stock. | `src/MarKetHub.MVC/Infrastructure/PendingOrderCleanupService.cs`, `src/MarKetHub.BLL/Services/OrderService.cs` |

## Ownership and state rules

- Get the customer ID from the authenticated identity, never from posted form or query-string data. Query each customer's cart and orders using both the row ID and customer ID.
- Reload product prices and availability from the database. Never trust a browser-supplied price, stock count, order status, or payment amount.
- Keep the external Stripe call outside the SQL transaction. If session creation fails, compensation must be idempotent so reserved stock is returned no more than once.
- A success or cancel redirect is not payment proof. Member E's signed Stripe webhook owns the transition to `Paid` and related commission processing.
- Session expiry and order cleanup must not release inventory while the payment session can still be completed.

## Configuration and local run

The MVC project references the pinned `Stripe.net` package through `MarKetHub.BLL`. Keep secret values out of tracked files. For local test mode, configure User Secrets or environment variables:

```powershell
dotnet user-secrets set "Stripe:SecretKey" "sk_test_..." --project src/MarKetHub.MVC
dotnet user-secrets set "Stripe:WebhookSecret" "whsec_..." --project src/MarKetHub.MVC
dotnet user-secrets set "Stripe:PublishableKey" "pk_test_..." --project src/MarKetHub.MVC
dotnet user-secrets set "App:PublicBaseUrl" "https://your-public-test-host" --project src/MarKetHub.MVC
```

Use a local HTTPS tunnel for `App:PublicBaseUrl` when testing Stripe redirects and webhooks from a local machine. In Production, the application requires `App:PublicBaseUrl` to be an absolute HTTPS URL. Configure the deployed secrets through the hosting platform's secret/environment-variable settings.

## Shared integration dependency

TASK-48 is a shared integration task: coordinate webhook event metadata and payment-state behavior with Member E before changing shared contracts. The development fake-payment simulator remains available only in Development and is a separate cleanup item from the Week 3 Member D implementation.
