using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Vyracare.Api.Finance.Features.Finance;

public static class FinancialEntryRequestFingerprint
{
    public static string Calculate(CreateFinancialEntryRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        var occurredAt = request.OccurredAt.Kind switch
        {
            DateTimeKind.Utc => request.OccurredAt,
            DateTimeKind.Local => request.OccurredAt.ToUniversalTime(),
            _ => DateTime.SpecifyKind(request.OccurredAt, DateTimeKind.Utc)
        };
        var canonical = new
        {
            Version = 1,
            Type = (int)request.Type,
            Status = (int)request.Status,
            Amount = request.Amount.ToString("G29", CultureInfo.InvariantCulture),
            Description = request.Description?.Trim(),
            Kind = (int)request.Kind,
            PaymentMethod = (int)request.PaymentMethod,
            Counterparty = Clean(request.Counterparty),
            Category = Clean(request.Category),
            Notes = Clean(request.Notes),
            OccurredAt = occurredAt.ToString("O", CultureInfo.InvariantCulture)
        };
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(canonical)))).ToLowerInvariant();
    }

    private static string? Clean(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();
}
