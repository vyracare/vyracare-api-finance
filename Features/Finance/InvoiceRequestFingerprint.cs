using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Vyracare.Api.Finance.Features.Finance;

// Experimental server-side fingerprint. It is not yet used by the endpoint.
public static class InvoiceRequestFingerprint
{
    public static string Calculate(CreateInvoiceRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        var dueAt = request.DueAt.Kind switch
        {
            DateTimeKind.Utc => request.DueAt,
            DateTimeKind.Local => request.DueAt.ToUniversalTime(),
            _ => DateTime.SpecifyKind(request.DueAt, DateTimeKind.Utc)
        };
        var canonical = new
        {
            Version = 1,
            Description = request.Description?.Trim(),
            Amount = request.Amount.ToString("G29", CultureInfo.InvariantCulture),
            DueAt = dueAt.ToString("O", CultureInfo.InvariantCulture),
            CustomerName = string.IsNullOrWhiteSpace(request.CustomerName) ? null : request.CustomerName.Trim(),
            PaymentMethod = (int)request.PaymentMethod,
            request.InstallmentCount
        };
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(canonical)))).ToLowerInvariant();
    }
}
