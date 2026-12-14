using MarketHub.BLL.Options;
using MarketHub.DAL.Data;

namespace MarketHub.MVC.Infrastructure;

/// <summary>
/// TASK-53. Fails FAST at startup when a required secret is missing, with a message that says exactly which key to set,
/// instead of crashing later in the middle of a checkout.
///  - Production: missing values are errors (the app does not start).
///  - Development: missing Stripe values are only warnings (you can still browse the catalog without Stripe).
/// The values themselves are NEVER written to the log.
/// </summary>
public static class StartupConfigurationCheck
{
    public sealed record Result(IReadOnlyList<string> Errors, IReadOnlyList<string> Warnings);

    public static Result Validate(IConfiguration config, IHostEnvironment env)
    {
        var errors = new List<string>();
        var warnings = new List<string>();

        // In Production a missing value is an error, in Development a warning.
        void Required(string key, string how, bool alwaysError = false)
        {
            if (!string.IsNullOrWhiteSpace(config[key])) return;
            var text = $"{key} is not set. {how}";
            if (alwaysError || env.IsProduction()) errors.Add(text); else warnings.Add(text);
        }

        // The connection string is needed in every environment (Program.cs also throws, this gives the hint).
        Required("ConnectionStrings:DefaultConnection",
            "dotnet user-secrets set \"ConnectionStrings:DefaultConnection\" \"<value>\"  (or env var ConnectionStrings__DefaultConnection)",
            alwaysError: true);

        Required($"{StripeOptions.SectionName}:SecretKey",
            "dotnet user-secrets set \"Stripe:SecretKey\" \"sk_test_...\"  (or env var Stripe__SecretKey)");
        Required($"{StripeOptions.SectionName}:WebhookSecret",
            "dotnet user-secrets set \"Stripe:WebhookSecret\" \"whsec_...\"  (the value printed by 'stripe listen')");
        Required($"{StripeOptions.SectionName}:PublishableKey",
            "dotnet user-secrets set \"Stripe:PublishableKey\" \"pk_test_...\"");

        var secretKey = config[$"{StripeOptions.SectionName}:SecretKey"];
        if (!string.IsNullOrWhiteSpace(secretKey) && !secretKey.StartsWith("sk_test_", StringComparison.Ordinal)
                                                  && !secretKey.StartsWith("rk_test_", StringComparison.Ordinal))
        {
            // This project is a test-mode project. A live key (sk_live_...) must never be used by mistake.
            errors.Add("Stripe:SecretKey is not a TEST key (it must start with sk_test_). This project runs in Stripe test mode only.");
        }

        var webhookSecret = config[$"{StripeOptions.SectionName}:WebhookSecret"];
        if (!string.IsNullOrWhiteSpace(webhookSecret) && !webhookSecret.StartsWith("whsec_", StringComparison.Ordinal))
        {
            errors.Add("Stripe:WebhookSecret does not look like a signing secret (it must start with whsec_).");
        }

        if (env.IsProduction())
        {
            Required("Seed:AdminEmail", "dotnet user-secrets set \"Seed:AdminEmail\" \"<email>\"  (or env var Seed__AdminEmail)");
            Required("Seed:AdminPassword", "dotnet user-secrets set \"Seed:AdminPassword\" \"<password>\"  (or env var Seed__AdminPassword)");

            // The demo accounts share a password that is written in the source code. They must not exist in Production.
            if (config.GetValue<bool>("Seed:SeedDemoData"))
            {
                errors.Add("Seed:SeedDemoData must be false in Production (demo accounts use a well-known password).");
            }

            if (config["AllowedHosts"] is null or "*")
            {
                warnings.Add("AllowedHosts is '*'. Set it to your real host name, for example \"AllowedHosts\": \"shop.example.com\".");
            }

            var publicBaseUrl = config["App:PublicBaseUrl"];
            if (string.IsNullOrWhiteSpace(publicBaseUrl))
            {
                errors.Add("App:PublicBaseUrl is not set. Configure the public HTTPS origin used for Stripe return links.");
            }
            else if (!Uri.TryCreate(publicBaseUrl, UriKind.Absolute, out var publicUri)
                     || publicUri.Scheme != Uri.UriSchemeHttps
                     || string.IsNullOrWhiteSpace(publicUri.Host))
            {
                errors.Add("App:PublicBaseUrl must be an absolute HTTPS URL in Production.");
            }
        }

        return new Result(errors, warnings);
    }

    /// <summary>Throws one exception that lists every problem, so you fix them all in one go.</summary>
    public static void ThrowIfInvalid(Result result)
    {
        if (result.Errors.Count == 0) return;
        throw new InvalidOperationException(
            "Configuration is not valid:" + Environment.NewLine + " - " + string.Join(Environment.NewLine + " - ", result.Errors));
    }
}
