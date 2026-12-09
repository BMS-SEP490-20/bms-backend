namespace BMS.Application.Options;

/// <summary>
/// Configuration options bound to the <c>SePay</c> section for VietQR bank-transfer checkout
/// and fail-closed webhook authentication (UC87).
/// </summary>
/// <remarks>
/// Production values (especially <see cref="WebhookApiKey"/> and <see cref="AccountNumber"/>)
/// must be supplied through environment variables or a secret manager rather than source control.
/// </remarks>
public sealed class SePayOptions
{
    /// <summary>Configuration section key in <c>appsettings.json</c> and environment variables.</summary>
    public const string SectionName = "SePay";

    /// <summary>Clinic beneficiary bank account number embedded into generated VietQR codes.</summary>
    public string AccountNumber { get; set; } = string.Empty;

    /// <summary>NAPAS/SePay bank identifier code (e.g., <c>MB</c>, <c>VCB</c>, <c>TCB</c>).</summary>
    public string BankCode { get; set; } = string.Empty;

    /// <summary>Beneficiary account holder name displayed to patients on the VietQR checkout screen.</summary>
    public string AccountName { get; set; } = string.Empty;

    /// <summary>
    /// Shared secret validated on incoming SePay webhook callbacks (<c>Authorization: Apikey ...</c>).
    /// When empty, webhook reconciliation fails closed and rejects all unauthenticated callbacks.
    /// </summary>
    public string WebhookApiKey { get; set; } = string.Empty;

    /// <summary>Prefix prepended to deterministic transfer descriptions for automated invoice reconciliation.</summary>
    public string PaymentPrefix { get; set; } = "SEVQR";

    /// <summary>
    /// Enables instant sandbox/demo payment simulation (<c>DEMO-*</c> references) for the owning patient.
    /// Intended strictly for isolated <c>Development</c>/evaluation environments; must remain <c>false</c> in Production.
    /// </summary>
    public bool EnableSandbox { get; set; }
}
