using Vyracare.Api.Finance.Features.Finance;
using Vyracare.Api.Finance.Features.Finance.Shared.Domain;
using Xunit;

namespace Vyracare.Api.Finance.Tests;

public sealed class InvoiceRequestFingerprintTests
{
    private static CreateInvoiceRequest Request() => new("Synthetic", 100.0m,
        new DateTime(2026, 12, 15, 12, 0, 0, DateTimeKind.Utc), "Customer", PaymentMethod.Pix, 3);

    [Fact]
    public void EquivalentNormalizedRequestsHaveSameFingerprint()
    {
        var original = Request();
        var equivalent = original with { Description = " Synthetic ", CustomerName = " Customer ", Amount = 100.00m,
            DueAt = DateTime.SpecifyKind(original.DueAt, DateTimeKind.Unspecified) };
        Assert.Equal(InvoiceRequestFingerprint.Calculate(original), InvoiceRequestFingerprint.Calculate(equivalent));
    }

    [Fact]
    public void MeaningfulDifferencesChangeFingerprint()
    {
        var original = Request();
        var fingerprint = InvoiceRequestFingerprint.Calculate(original);
        Assert.NotEqual(fingerprint, InvoiceRequestFingerprint.Calculate(original with { Amount = 100.01m }));
        Assert.NotEqual(fingerprint, InvoiceRequestFingerprint.Calculate(original with { InstallmentCount = 2 }));
        Assert.NotEqual(fingerprint, InvoiceRequestFingerprint.Calculate(original with { PaymentMethod = PaymentMethod.Cash }));
        Assert.NotEqual(fingerprint, InvoiceRequestFingerprint.Calculate(original with { DueAt = original.DueAt.AddDays(1) }));
        Assert.NotEqual(fingerprint, InvoiceRequestFingerprint.Calculate(original with { CustomerName = "Other" }));
    }
}
