using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using BTCPayServer.Abstractions.Contracts;
using BTCPayServer.Data;
using BTCPayServer.Payments;
using BTCPayServer.Plugins.Decred.Payments;
using BTCPayServer.Services.Invoices;
using BTCPayServer.Services.Stores;
using Microsoft.Extensions.Logging;

namespace BTCPayServer.Plugins.Decred.Services;

// One-time startup backfill that copies any pre-existing StoreData DCR account
// configuration into StoreSettings when no authoritative assignment row exists yet.
// Prevents legacy stores upgraded from versions prior to DecredAccountAssignmentStore
// from losing their admin-assigned account if a non-admin runs Greenfield DELETE + PUT.
public sealed class DecredAccountAssignmentBackfillService(
    StoreRepository storeRepository,
    PaymentMethodHandlerDictionary handlers,
    IDecredAccountAssignmentStore accountStore,
    ILogger<DecredAccountAssignmentBackfillService> logger) : IStartupTask
{
    public async Task ExecuteAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            var stores = await storeRepository.GetStores(null);
            await BackfillStoresAsync(stores, handlers, accountStore, logger, cancellationToken);
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            logger.LogWarning(ex, "Failed to backfill legacy Decred account assignments on startup");
        }
    }

    internal static async Task<int> BackfillStoresAsync(
        IEnumerable<StoreData> stores,
        PaymentMethodHandlerDictionary handlers,
        IDecredAccountAssignmentStore accountStore,
        ILogger? logger = null,
        CancellationToken cancellationToken = default)
    {
        var decredHandlers = handlers.OfType<DecredLikePaymentMethodHandler>().ToList();
        if (decredHandlers.Count == 0)
            return 0;

        var backfilled = 0;
        foreach (var store in stores)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (string.IsNullOrEmpty(store.Id))
                continue;

            foreach (var handler in decredHandlers)
            {
                try
                {
                    var config = store.GetPaymentMethodConfig<DecredPaymentPromptDetails>(
                        handler.PaymentMethodId, handlers);
                    if (config == null)
                        continue;

                    var existing = await accountStore.GetAssignedAccountAsync(store.Id, handler.CryptoCode);
                    if (existing != null)
                        continue;

                    var account = DecredPaymentPromptDetails.NormalizeAccountName(config.AccountName);
                    await accountStore.SetAssignedAccountAsync(store.Id, handler.CryptoCode, account);
                    backfilled++;
                }
                catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
                {
                    // Continue remaining stores instead of aborting the whole backfill on one failure.
                    logger?.LogWarning(ex,
                        "Failed to backfill legacy {CryptoCode} account assignment for store {StoreId}",
                        handler.CryptoCode, store.Id);
                }
            }
        }

        if (backfilled > 0)
        {
            logger?.LogInformation(
                "Backfilled authoritative Decred account assignments for {Count} legacy store configuration(s)",
                backfilled);
        }

        return backfilled;
    }
}
