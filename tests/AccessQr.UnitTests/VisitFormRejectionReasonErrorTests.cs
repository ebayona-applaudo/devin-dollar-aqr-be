using System.Globalization;
using AccessQr.Api.Errors;
using Xunit;

namespace AccessQr.UnitTests;

public sealed class VisitFormRejectionReasonErrorTests
{
    [Theory]
    [InlineData("es", "Debe haber al menos un motivo de rechazo activo.")]
    [InlineData("en", "At least one rejection reason must be active.")]
    public void All_inactive_error_is_localized(string language, string message)
    {
        var previous = CultureInfo.CurrentUICulture;
        try
        {
            CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo(language);
            Assert.Equal(message, ApiErrorMiddleware.Translate("VISIT_FORM_REJECTION_REASON_REQUIRED"));
        }
        finally
        {
            CultureInfo.CurrentUICulture = previous;
        }
    }
}
