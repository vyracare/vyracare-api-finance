namespace Vyracare.Api.Finance.Common.Configuration;

public sealed class MongoOptions
{
    public const string SectionName = "Mongo";
    public string ConnectionString { get; set; } = "mongodb://localhost:27017";
    public string Database { get; set; } = "vyracare_db";
}

public sealed class JwtOptions
{
    public const string SectionName = "Jwt";
    public string Issuer { get; set; } = string.Empty;
    public string Audience { get; set; } = string.Empty;
    public string Key { get; set; } = string.Empty;
}

public sealed class CorsOptions
{
    public const string SectionName = "Cors";
    public string AllowedOrigins { get; set; } = "*";
}

public sealed class FinanceOptions
{
    public const string SectionName = "Finance";
    public string TimeZone { get; set; } = "America/Sao_Paulo";
    // Disabled until compatible clients, CORS and rollout are verified.
    public bool RequireInvoiceClientV2 { get; set; }
    public string[] RequireInvoiceClientV2ForTenants { get; set; } = [];
    public string[] PauseInvoiceCreationForTenants { get; set; } = [];
    // Disabled by default. Enable only after the matching finance MFE supports
    // the v2 header and encrypted pending-operation recovery for the tenant.
    public bool RequireEntryClientV2 { get; set; }
    public string[] RequireEntryClientV2ForTenants { get; set; } = [];
    public string[] PauseEntryCreationForTenants { get; set; } = [];

    public bool IsInvoiceCreationPaused(string tenantId) =>
        PauseInvoiceCreationForTenants.Contains(tenantId, StringComparer.Ordinal);

    public bool RequiresInvoiceClientV2(string tenantId) =>
        RequireInvoiceClientV2 || RequireInvoiceClientV2ForTenants.Contains(tenantId, StringComparer.Ordinal);

    public bool IsEntryCreationPaused(string tenantId) =>
        PauseEntryCreationForTenants.Contains(tenantId, StringComparer.Ordinal);

    public bool RequiresEntryClientV2(string tenantId) =>
        RequireEntryClientV2 || RequireEntryClientV2ForTenants.Contains(tenantId, StringComparer.Ordinal);
}
