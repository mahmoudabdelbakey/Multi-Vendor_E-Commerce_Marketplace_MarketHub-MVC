# MarketHub

Multi-vendor marketplace. ASP.NET Core MVC (.NET 10), SQL Server, EF Core, ASP.NET Identity, Stripe Checkout (**test mode only**).

```
src/
  MarKetHub.MVC   web app (controllers, views, areas Admin/Vendor)
  MarKetHub.BLL   business services
  MarKetHub.DAL   DbContext, entities, migrations, seeder
```

## 1. Requirements

| Tool | Notes |
|---|---|
| .NET 10 SDK | `dotnet --version` must print 10.x |
| SQL Server | SQL Server Express / LocalDB / Docker, any edition |
| EF Core tools | `dotnet tool install --global dotnet-ef` |
| Stripe account (test mode) | free, no card needed |
| Stripe CLI | https://stripe.com/docs/stripe-cli, then `stripe login` |

## 2. Secrets (never commit them)

Secrets live in **user-secrets** (Development) or **environment variables** (Production). They are NOT in `appsettings*.json`.
Run these from the folder `src\MarKetHub.MVC` (the project already has a `UserSecretsId`):

```powershell
cd src\MarKetHub.MVC

# Database (edit server/database to match your machine)
dotnet user-secrets set "ConnectionStrings:DefaultConnection" "Server=.;Database=MarketHub;Trusted_Connection=True;TrustServerCertificate=True"

# First Super Admin (created by the seeder on first run)
dotnet user-secrets set "Seed:AdminEmail"    "admin@markethub.local"
dotnet user-secrets set "Seed:AdminPassword" "ChangeMe123"

# Stripe test keys: Dashboard -> Developers -> API keys (make sure "Test mode" is ON)
dotnet user-secrets set "Stripe:SecretKey"      "sk_test_..."
dotnet user-secrets set "Stripe:PublishableKey" "pk_test_..."
# Stripe:WebhookSecret is printed by "stripe listen" (step 5)
dotnet user-secrets set "Stripe:WebhookSecret"  "whsec_..."
```

Password rule: at least 8 characters, one upper, one lower, one digit.

Environment variables use `__` instead of `:` (for example `Stripe__SecretKey`, `ConnectionStrings__DefaultConnection`, `Seed__AdminPassword`).

The app checks these values at startup. A missing one stops the app with a message that names the key.
In Production it also refuses to start when `Seed:SeedDemoData` is true or the Stripe key is not a `sk_test_` key.

## 3. Database

The migrations are in `MarKetHub.DAL`. **The app applies them automatically at startup** (`DbSeeder`), so a normal run needs no extra command.
To create/update the database yourself, or to add a migration:

```powershell
# from the repository root
dotnet ef database update --project src\MarKetHub.DAL --startup-project src\MarKetHub.MVC
dotnet ef migrations add <Name> --project src\MarKetHub.DAL --startup-project src\MarKetHub.MVC
```

## 4. Run

```powershell
cd src\MarKetHub.MVC
dotnet run --launch-profile https
```

Open https://localhost:7001 (first time: `dotnet dev-certs https --trust`).
`launchSettings.json` sets `ASPNETCORE_ENVIRONMENT=Development`, which turns on the demo data and detailed errors.

## 5. Stripe webhook (needed to mark orders as Paid)

Keep this running in a second terminal while you test payments:

```powershell
stripe listen --forward-to https://localhost:7001/stripe/webhook --skip-verify --events checkout.session.completed,checkout.session.expired,checkout.session.async_payment_succeeded,checkout.session.async_payment_failed
```

It prints `Ready! Your webhook signing secret is whsec_...`. Put that value in `Stripe:WebhookSecret` (step 2) and restart the app.
`--skip-verify` is only for the local self-signed certificate. If you forward to `http://localhost:5001/stripe/webhook` instead, drop it.

Test card: `4242 4242 4242 4242`, any future date, any CVC, any ZIP.
Declined card: `4000 0000 0000 0002`.

## 6. Test accounts

| Role | Email | Password |
|---|---|---|
| Super Admin | the value of `Seed:AdminEmail` | the value of `Seed:AdminPassword` |
| Vendor (approved) | `vendor1@demo.test`, `vendor2@demo.test` | `Demo@12345` |
| Vendor (pending approval) | `pending@demo.test` | `Demo@12345` |
| Customer | `customer@demo.test` | `Demo@12345` |

The demo accounts exist only when `Seed:SeedDemoData` is true (Development does this by default). Anyone can also register as a new Customer and apply to become a vendor from the "Sell on MarketHub" page.

## 7. Quick check after the first run

1. Log in as the admin, open **Admin > Vendors**, approve `pending@demo.test`.
2. Log in as `customer@demo.test`, add a product to the cart, check out with the test card.
3. With `stripe listen` running, the order becomes **Paid** and the vendor sees it under **Vendor > Orders**.

## 8. Production notes

* Set `ASPNETCORE_ENVIRONMENT=Production` and provide every secret from step 2 as environment variables.
* `appsettings.Production.json` turns off demo data and lowers log noise. Set `AllowedHosts` and `App:PublicBaseUrl` to your real host.
* Cookies are `Secure` and `HttpOnly`, HSTS is on, and errors show the generic error page (no stack traces) outside Development.
* Create a webhook endpoint in the Stripe Dashboard (test mode) for `https://<host>/stripe/webhook` and use its signing secret.
* Do not commit: `appsettings.*.local.json`, `*.csproj.user`, `bin/`, `obj/`, `wwwroot/uploads/`.
