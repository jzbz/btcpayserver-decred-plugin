using System;
using BTCPayServer.Client.Models;
using Newtonsoft.Json;

namespace BTCPayServer.Plugins.Decred.Payments;

public class DecredPaymentPromptDetails
{
    public const string DefaultAccountName = "default";

    [JsonProperty("accountName")]
    public string AccountName { get; set; } = DefaultAccountName;

    [JsonProperty("invoiceSettledConfirmationThreshold")]
    public int? InvoiceSettledConfirmationThreshold { get; set; }

    public static string NormalizeAccountName(string? accountName) =>
        string.IsNullOrWhiteSpace(accountName) ? DefaultAccountName : accountName.Trim();

    // Confirmations a payment needs before it settles: the store's own
    // threshold when one is set, otherwise the invoice's speed policy. The
    // listener and the checkout both ask here so they cannot disagree.
    public static int RequiredConfirmations(DecredPaymentPromptDetails? details, SpeedPolicy speedPolicy) =>
        Math.Max(0, details?.InvoiceSettledConfirmationThreshold ?? ConfirmationRequired(speedPolicy));

    // Mirrors the mapping the core Bitcoin listener uses for its speed policy.
    static int ConfirmationRequired(SpeedPolicy speedPolicy) => speedPolicy switch
    {
        SpeedPolicy.HighSpeed => 0,
        SpeedPolicy.MediumSpeed => 1,
        SpeedPolicy.LowMediumSpeed => 2,
        SpeedPolicy.LowSpeed => 6,
        _ => 6
    };
}
