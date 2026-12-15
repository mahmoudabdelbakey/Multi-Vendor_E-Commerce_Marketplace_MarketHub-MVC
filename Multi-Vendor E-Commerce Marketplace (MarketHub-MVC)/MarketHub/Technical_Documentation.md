# MarketHub: Technical Documentation

Multi-vendor marketplace built with ASP.NET Core MVC (.NET 10), EF Core, SQL Server, ASP.NET Identity and Stripe (test mode).
This file is the reference for new team members. Diagrams use Mermaid (GitHub renders them automatically).

## 1. Layers

The solution has three projects. Dependencies point one way only: MVC -> BLL -> DAL.

```mermaid
flowchart TD
    subgraph MVC["MarKetHub.MVC (presentation)"]
        C["Controllers and Areas (Admin, Vendor)"]
        V["Razor views and ViewModels"]
        W["StripeWebhookController"]
        J["PendingOrderCleanupService (hosted service)"]
        F["Infrastructure/Features: DI per member"]
    end
    subgraph BLL["MarKetHub.BLL (business logic)"]
        S["Services: Order, Checkout, Payment, Product, Vendor, Admin, Commission, Cart, Review"]
        R["Result, Result of T, PagedResult of T"]
        I["Interfaces (IServices.cs, frozen contracts)"]
    end
    subgraph DAL["MarKetHub.DAL (data)"]
        D["ApplicationDbContext (Unit of Work)"]
        E["Entities, Enums, Configurations"]
        M["Migrations and Seeder"]
    end
    DB[("SQL Server")]
    STRIPE(["Stripe"])

    C --> I
    V --> C
    W --> I
    J --> I
    I --> S
    S --> D
    D --> DB
    S --> STRIPE
    STRIPE -- "webhook" --> W
```

| Layer | Responsibility | Must not |
|---|---|---|
| MVC | HTTP, validation of input shape, authorization attributes, views, TempData messages, Post-Redirect-Get | contain business rules or touch `DbContext` directly |
| BLL | All business rules, transactions, mapping to DTOs, returns `Result` objects | know about HTTP or Razor |
| DAL | Entities, EF configuration, migrations, seeding | contain business rules |

Conventions: services return `Result` / `Result<T>` (a not-found result maps to HTTP 404); lists use `PagedResult<T>`; every POST is protected by the global antiforgery filter; each team member registers services in `Infrastructure/Features/*Feature.cs`.

## 2. Database

```mermaid
erDiagram
    ApplicationUser ||--o| VendorProfile : "has (vendors)"
    ApplicationUser ||--o{ Order : places
    ApplicationUser ||--o{ CartItem : has
    ApplicationUser ||--o{ Review : writes
    VendorProfile ||--o{ Product : sells
    VendorProfile ||--o{ OrderItem : fulfils
    VendorProfile ||--o{ CommissionRecord : earns
    Category ||--o{ Product : groups
    Product ||--o{ ProductImage : has
    Product ||--o{ CartItem : "in carts"
    Product ||--o{ Review : "reviewed in"
    Product ||--o{ OrderItem : "sold as"
    Order ||--|{ OrderItem : contains
    Order ||--o{ Payment : "paid by"
    OrderItem ||--o| CommissionRecord : "generates"
    CommissionSetting ||--o{ CommissionRecord : "rate used"

    ApplicationUser {
        string Id PK
        string FullName
        bool IsActive
        datetime CreatedAt
    }
    VendorProfile {
        int Id PK
        string UserId FK
        string StoreName
        enum Status "Pending, Approved, Rejected, Suspended"
        string RejectionReason
    }
    Product {
        int Id PK
        int VendorProfileId FK
        int CategoryId FK
        string Name
        decimal Price
        int StockQuantity
        bool IsActive
        string ModerationReason "set when hidden by admin"
        datetime ModeratedAt
    }
    Order {
        int Id PK
        string OrderNumber
        string CustomerId FK
        enum Status "PendingPayment, Paid, Completed, Cancelled"
        decimal TotalAmount
    }
    OrderItem {
        int Id PK
        int OrderId FK
        int ProductId FK
        int VendorProfileId FK
        string ProductNameSnapshot
        decimal UnitPrice
        int Quantity
        enum FulfillmentStatus "Pending, Shipped, Delivered, Cancelled"
    }
    Payment {
        int Id PK
        int OrderId FK
        string StripeCheckoutSessionId
        string StripePaymentIntentId
        enum Status "Pending, Succeeded, Failed, Expired"
    }
    CommissionRecord {
        int Id PK
        int OrderItemId FK
        int VendorProfileId FK
        int CommissionSettingId FK
        decimal GrossAmount
        decimal RatePercentSnapshot
        decimal CommissionAmount
        decimal VendorNetAmount
        enum Status "Recorded, Reversed"
    }
    CommissionSetting {
        int Id PK
        decimal RatePercent
        datetime EffectiveFrom
        bool IsActive
    }
    StripeWebhookEvent {
        int Id PK
        string StripeEventId "unique, idempotency"
        string EventType
        datetime ProcessedAt
    }
```

`Category`, `ProductImage`, `CartItem` and `Review` are simple supporting tables (see the entity classes in `DAL/Entities`). `StripeWebhookEvent` has no foreign keys: it only remembers which Stripe events were already processed.

Design decisions worth knowing:
- **Snapshots.** `OrderItem` copies the product name and unit price, and `CommissionRecord` copies the commission rate. Changing a product or the commission later never changes old orders.
- **One commission record per order item**, created when the order is paid and marked `Reversed` if the order is cancelled.
- **Stock** is reserved when checkout starts, inside one database transaction, and released if the order is cancelled or expires.
- Migrations are in `DAL/Data/Migrations` and are applied at startup by the seeder.

## 3. Order lifecycle and statuses

```mermaid
stateDiagram-v2
    [*] --> PendingPayment: checkout started, stock reserved
    PendingPayment --> Paid: Stripe payment succeeded
    PendingPayment --> Cancelled: payment failed, expired, or cancelled
    Paid --> Completed: all items Delivered
    Paid --> Cancelled: cancelled, commission Reversed
    Completed --> [*]
    Cancelled --> [*]
```

Each order item has its own fulfillment status, controlled by its vendor:

```mermaid
stateDiagram-v2
    [*] --> Pending
    Pending --> Shipped: vendor ships
    Shipped --> Delivered: vendor marks delivered
    Pending --> Cancelled: order cancelled
    Delivered --> [*]
    Cancelled --> [*]
```

| Enum | Values |
|---|---|
| OrderStatus | PendingPayment, Paid, Completed, Cancelled |
| FulfillmentStatus | Pending, Shipped, Delivered, Cancelled |
| PaymentStatus | Pending, Succeeded, Failed, Expired |
| CommissionStatus | Recorded, Reversed |
| VendorStatus | Pending, Approved, Rejected, Suspended |

Vendor statuses: a new vendor is `Pending`; the Super Admin sets `Approved` or `Rejected` (with a reason). An approved vendor can be `Suspended`. Only `Approved` vendors can manage products and orders (`ApprovedVendor` policy, checked against the database on every request).

Product visibility: `IsActive=false` hides a product. If the admin hides it, `ModerationReason` is filled and the vendor cannot show it again; only the admin can restore it.

## 4. Payment and webhook flow

```mermaid
sequenceDiagram
    actor Customer
    participant MVC as Checkout (MVC)
    participant BLL as Checkout and Payment services
    participant DB as SQL Server
    participant Stripe
    participant WH as StripeWebhookController (/stripe/webhook)

    Customer->>MVC: Place order (cart + shipping)
    MVC->>BLL: Create order
    BLL->>DB: Transaction: Order (PendingPayment), OrderItems, reserve stock, Payment (Pending)
    BLL->>Stripe: Create Checkout Session
    Stripe-->>BLL: Session id and URL
    BLL-->>Customer: Redirect to Stripe
    Customer->>Stripe: Pay (test card)
    Stripe->>WH: POST event (signed)
    WH->>WH: Verify signature
    WH->>DB: Event id already stored? (StripeWebhookEvent)
    alt new event
        WH->>BLL: Handle event
        BLL->>DB: Payment Succeeded, Order Paid, commission records
        WH->>DB: Save StripeEventId
    else duplicate
        WH-->>Stripe: 200 OK, nothing done
    end
    Stripe-->>Customer: Redirect to success page
```

Handled events:

| Stripe event | Effect |
|---|---|
| `checkout.session.completed` | Payment Succeeded, Order Paid, commissions recorded |
| `checkout.session.async_payment_succeeded` | same as above (delayed payment methods) |
| `checkout.session.expired` | Payment Expired, Order Cancelled, stock released |
| `checkout.session.async_payment_failed` | Payment Failed, Order Cancelled, stock released |

Safety rules:
- The webhook is the source of truth. The success page never marks an order as paid.
- Every event is stored by `StripeEventId`, so Stripe retries and duplicates are ignored (idempotent).
- `PendingOrderCleanupService` runs every 10 minutes and cancels `PendingPayment` orders older than the checkout expiry (`CheckoutExpiryMinutes`, default 30) plus a 5-minute margin, releasing their stock.
- Secrets (Stripe keys, webhook secret) come from configuration or user-secrets, never from the repository.

Local testing: `stripe listen --forward-to https://localhost:<port>/stripe/webhook`, then use the test card 4242 4242 4242 4242.

## 5. Roles and policies

| Role | Who | Can do |
|---|---|---|
| Customer | any registered user | browse, cart, checkout, see own orders, write reviews |
| Vendor | user who applied for a store | apply for a store; once approved, manage own products and fulfil own order items |
| SuperAdmin | platform owner | approve, reject or suspend vendors, set the commission rate, moderate products, see the dashboard and commission report |

| Policy | Rule | Used on |
|---|---|---|
| `ApprovedVendor` | role Vendor and vendor status `Approved` (database check on every request) | Vendor area controllers |
| `SuperAdminOnly` | role SuperAdmin | all Admin area controllers (`AdminControllerBase`) |
| Fallback policy | any logged-in user | everything else unless marked `[AllowAnonymous]` (store, product pages, login, register, webhook) |

## 6. Admin area

| Page | Route | Purpose |
|---|---|---|
| Dashboard | `/Admin/Dashboard` | sales, commissions, vendors by status, orders by status, top vendors |
| Vendor applications | `/Admin/VendorApplications` | approve, reject, suspend |
| Commission | `/Admin/Commission` | current rate, history, report |
| Products | `/Admin/Products` | search all products, hide with a reason, restore |

## 7. Continuous integration

`.github/workflows/ci.yml` restores and builds the solution on every pull request to `develop` or `main`. A failed build blocks the merge once branch protection requires the "Restore and build" check.
