using System.Collections.Generic;
using System.Linq;
using BTCPayServer.Abstractions.Contracts;
using BTCPayServer.Payments;

namespace BTCPayServer.Plugins.Decred.Services;

public class DecredSyncSummaryProvider(DecredRpcProvider rpcProvider) : ISyncSummaryProvider
{
    public bool AllAvailable() => rpcProvider.GetCryptoCodes().All(rpcProvider.IsAvailable);

    public string Partial => "Decred/DecredSyncSummary";

    public IEnumerable<ISyncStatus> GetStatuses() =>
        rpcProvider.GetCryptoCodes().Select(c => new DecredSyncStatus
        {
            PaymentMethodId = PaymentTypes.CHAIN.GetPaymentMethodId(c).ToString(),
            CryptoCode = c,
            Summary = rpcProvider.GetSummary(c)
        });
}

public sealed record DecredSyncStatus : ISyncStatus
{
    public required string PaymentMethodId { get; set; }
    public required string CryptoCode { get; init; }
    public DecredLikeSummary? Summary { get; init; }
    public bool Available => Summary is { WalletAvailable: true, Synced: true };
}
