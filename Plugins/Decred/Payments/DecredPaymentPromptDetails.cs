using System;
using BTCPayServer.Client.Models;
using Newtonsoft.Json;

namespace BTCPayServer.Plugins.Decred.Payments;

public class DecredPaymentPromptDetails
{
    public const string DefaultAccountName = "default";

    [JsonProperty("accountName", NullValueHandling = NullValueHandling.Ignore)]
    public string? AccountName { get; set; } = DefaultAccountName;

    [JsonProperty("invoiceSettledConfirmationThreshold")]
    public int? InvoiceSettledConfirmationThreshold { get; set; }

    public static string NormalizeAccountName(string? accountName) =>
        string.IsNullOrWhiteSpace(accountName) ? DefaultAccountName : accountName.Trim();

    // Confirmations a payment needs before it settles: the store's own
    // threshold when one is set (clamped to >= 1), otherwise the invoice's
    // speed policy. The listener, checkout, and invoice views all ask here so
    // they cannot disagree.
    public static int RequiredConfirmations(DecredPaymentPromptDetails? details, SpeedPolicy speedPolicy) =>
        Math.Max(1, details?.InvoiceSettledConfirmationThreshold ?? ConfirmationRequired(speedPolicy));

    // On Decred, block N+1's PoS stakeholders can still disapprove block N's
    // regular transaction tree, and BTCPay stops monitoring invoices as soon as
    // they settle. Default speed policies therefore require at least 2
    // confirmations (1 block + 1 PoS vote approval), while explicit per-store
    // Confirmation Threshold overrides down to 1 remain supported.
    static int ConfirmationRequired(SpeedPolicy speedPolicy) => speedPolicy.Normalize() switch
    {
        SpeedPolicy.MediumSpeed => 2,
        SpeedPolicy.LowMediumSpeed => 4,
        SpeedPolicy.LowSpeed => 6,
        _ => 6
    };
}
