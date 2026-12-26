using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using BTCPayServer.Abstractions.Constants;
using BTCPayServer.Client;
using BTCPayServer.Data;
using BTCPayServer.Payments;
using BTCPayServer.Plugins.Decred.Payments;
using BTCPayServer.Plugins.Decred.RPC;
using BTCPayServer.Plugins.Decred.RPC.Models;
using BTCPayServer.Plugins.Decred.Services;
using BTCPayServer.Services.Invoices;
using BTCPayServer.Services.Stores;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging;
using Newtonsoft.Json.Linq;

namespace BTCPayServer.Plugins.Decred.Controllers;

[Authorize(AuthenticationSchemes = AuthenticationSchemes.Cookie)]
[Authorize(Policy = Policies.CanModifyStoreSettings, AuthenticationSchemes = AuthenticationSchemes.Cookie)]
[Route("stores/{storeId}/decredlike/{cryptoCode}")]
public class DecredLikeStoreController(
    DecredRpcProvider rpcProvider,
    PaymentMethodHandlerDictionary handlers,
    StoreRepository storeRepo,
    IAuthorizationService authorizationService,
    ILogger<DecredLikeStoreController> logger,
    IDecredAccountAssignmentStore? accountStore = null,
    DecredSendTracker? sendTracker = null) : Controller
{
    const string ReceiveAddressTempDataKey = "DecredReceiveAddress";
    readonly DecredSendTracker _sendTracker = sendTracker ?? new DecredSendTracker();

    async Task<bool> IsServerAdminAsync() =>
        (await authorizationService.AuthorizeAsync(User, Policies.CanModifyServerSettings)).Succeeded;

    StoreData StoreData => HttpContext.GetStoreData();

    // The route takes any crypto code, but only a chain this plugin registered
    // may be read or configured through it: saving under another code would
    // replace that payment method's own settings.
    bool TryResolveCryptoCode(string cryptoCode, out string normalized)
    {
        normalized = cryptoCode.ToUpperInvariant();
        return handlers.TryGetValue(PaymentTypes.CHAIN.GetPaymentMethodId(normalized), out var handler) &&
               handler is DecredLikePaymentMethodHandler;
    }

    bool TryResolveWalletClient(string cryptoCode, out string normalized, [NotNullWhen(true)] out JsonRpcClient? walletClient)
    {
        walletClient = null;
        if (!TryResolveCryptoCode(cryptoCode, out normalized))
            return false;

        walletClient = rpcProvider.GetWalletClient(normalized);
        return walletClient != null;
    }

    IActionResult RedirectToSettings(string cryptoCode) =>
        RedirectToAction(nameof(GetStoreDecredLikePaymentMethod),
            new { storeId = StoreData.Id, cryptoCode });

    [HttpGet("")]
    public async Task<IActionResult> GetStoreDecredLikePaymentMethod(string cryptoCode)
    {
        if (!TryResolveCryptoCode(cryptoCode, out cryptoCode))
            return NotFound();

        var pmi = PaymentTypes.CHAIN.GetPaymentMethodId(cryptoCode);
        var enabled = !StoreData.GetStoreBlob().IsExcluded(pmi);
        var config = StoreData.GetPaymentMethodConfig<DecredPaymentPromptDetails>(pmi, handlers)
            ?? new DecredPaymentPromptDetails();

        var isServerAdmin = await IsServerAdminAsync();
        var configuredAccount = await GetConfiguredAccountAsync(cryptoCode);
        var model = new DecredStoreViewModel
        {
            CryptoCode = cryptoCode,
            Enabled = enabled,
            AccountName = configuredAccount,
            InvoiceSettledConfirmationThreshold = config.InvoiceSettledConfirmationThreshold,
            IsServerAdmin = isServerAdmin,
            GeneratedReceiveAddress = TempData?[ReceiveAddressTempDataKey] as string
        };
        PopulateWalletStatus(model);
        if (isServerAdmin)
            await PopulateAdminWalletDetails(cryptoCode, model, HttpContext.RequestAborted);

        return View("Decred/GetStoreDecredLikePaymentMethod", model);
    }

    [HttpPost("")]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> SetStoreDecredLikePaymentMethod(string cryptoCode,
        DecredStoreViewModel model)
    {
        if (!TryResolveCryptoCode(cryptoCode, out cryptoCode))
            return NotFound();

        var isServerAdmin = await IsServerAdminAsync();
        var existingAccount = await GetConfiguredAccountAsync(cryptoCode);

        // min="1" on the input is only a hint to the browser.
        if (model.InvoiceSettledConfirmationThreshold < 1)
            ModelState.AddModelError(nameof(model.InvoiceSettledConfirmationThreshold),
                "The confirmation threshold must be at least 1.");

        if (!ModelState.IsValid)
        {
            model.CryptoCode = cryptoCode;
            model.IsServerAdmin = isServerAdmin;
            if (!isServerAdmin)
                model.AccountName = existingAccount;
            PopulateWalletStatus(model);
            if (isServerAdmin)
                await PopulateAdminWalletDetails(cryptoCode, model, HttpContext.RequestAborted);
            return View("Decred/GetStoreDecredLikePaymentMethod", model);
        }

        var pmi = PaymentTypes.CHAIN.GetPaymentMethodId(cryptoCode);

        var storeBlob = StoreData.GetStoreBlob();
        storeBlob.SetExcluded(pmi, !model.Enabled);
        StoreData.SetStoreBlob(storeBlob);

        // The dcrwallet instance is shared across the server, so only server
        // admins may assign which wallet account a store receives into and
        // spends from; non-admin store owners keep the existing account.
        var accountName = isServerAdmin
            ? DecredPaymentPromptDetails.NormalizeAccountName(model.AccountName)
            : existingAccount;

        var promptDetails = new DecredPaymentPromptDetails
        {
            AccountName = accountName,
            InvoiceSettledConfirmationThreshold = model.InvoiceSettledConfirmationThreshold
        };

        StoreData.SetPaymentMethodConfig(pmi, JObject.FromObject(promptDetails));

        await storeRepo.UpdateStore(StoreData);

        if (isServerAdmin && accountStore != null)
            await accountStore.SetAssignedAccountAsync(StoreData.Id, cryptoCode, accountName);

        TempData[WellKnownTempData.SuccessMessage] = $"{cryptoCode} payment method updated.";
        return RedirectToSettings(cryptoCode);
    }

    [HttpPost("accounts/create")]
    [ValidateAntiForgeryToken]
    [Authorize(Policy = Policies.CanModifyServerSettings, AuthenticationSchemes = AuthenticationSchemes.Cookie)]
    public async Task<IActionResult> CreateAccount(string cryptoCode, string? newAccountName)
    {
        if (!TryResolveWalletClient(cryptoCode, out cryptoCode, out var walletClient))
            return NotFound();

        var trimmed = newAccountName?.Trim();
        if (string.IsNullOrWhiteSpace(trimmed))
        {
            TempData[WellKnownTempData.ErrorMessage] = "Account name is required.";
            return RedirectToSettings(cryptoCode);
        }

        try
        {
            await walletClient.CreateNewAccountAsync(trimmed);
            TempData[WellKnownTempData.SuccessMessage] = $"Created wallet account '{trimmed}'.";
        }
        catch (JsonRpcException ex)
        {
            TempData[WellKnownTempData.ErrorMessage] = $"Failed to create account: {ex.Message}";
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Transport error creating {CryptoCode} wallet account {AccountName}",
                cryptoCode, trimmed);
            TempData[WellKnownTempData.ErrorMessage] = "Could not reach the wallet to create the account.";
        }

        return RedirectToSettings(cryptoCode);
    }

    [HttpPost("receive")]
    [ValidateAntiForgeryToken]
    [Authorize(Policy = Policies.CanModifyServerSettings, AuthenticationSchemes = AuthenticationSchemes.Cookie)]
    public async Task<IActionResult> GenerateReceiveAddress(string cryptoCode)
    {
        if (!TryResolveWalletClient(cryptoCode, out cryptoCode, out var walletClient))
            return NotFound();

        var account = await GetConfiguredAccountAsync(cryptoCode);
        try
        {
            var address = await walletClient.GetNewAddressAsync(account);
            if (string.IsNullOrEmpty(address))
            {
                TempData[WellKnownTempData.ErrorMessage] = "The wallet returned no address.";
            }
            else
            {
                TempData[ReceiveAddressTempDataKey] = address;
                TempData[WellKnownTempData.SuccessMessage] = $"Generated receive address in account '{account}'.";
            }
        }
        catch (JsonRpcException ex)
        {
            TempData[WellKnownTempData.ErrorMessage] = $"Failed to generate address: {ex.Message}";
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Transport error generating {CryptoCode} receive address", cryptoCode);
            TempData[WellKnownTempData.ErrorMessage] = "Could not reach the wallet to generate an address.";
        }

        return RedirectToSettings(cryptoCode);
    }

    // The dcrwallet instance is shared by the whole server, so sending funds is
    // restricted to server admins rather than store owners.
    [HttpGet("send")]
    [Authorize(Policy = Policies.CanModifyServerSettings, AuthenticationSchemes = AuthenticationSchemes.Cookie)]
    public async Task<IActionResult> WalletSend(string cryptoCode)
    {
        if (!TryResolveWalletClient(cryptoCode, out cryptoCode, out var walletClient))
            return NotFound();

        var model = new DecredWalletSendViewModel
        {
            CryptoCode = cryptoCode,
            AccountName = await GetConfiguredAccountAsync(cryptoCode),
            SubmissionToken = _sendTracker.IssueSubmissionToken()
        };
        await PopulateBalance(walletClient, model, HttpContext.RequestAborted);

        return View("Decred/WalletSend", model);
    }

    [HttpPost("send")]
    [ValidateAntiForgeryToken]
    [Authorize(Policy = Policies.CanModifyServerSettings, AuthenticationSchemes = AuthenticationSchemes.Cookie)]
    public async Task<IActionResult> WalletSend(string cryptoCode, DecredWalletSendViewModel model)
    {
        if (!TryResolveWalletClient(cryptoCode, out cryptoCode, out var walletClient))
            return NotFound();

        model.CryptoCode = cryptoCode;
        // The source account comes from the store configuration, never from the form.
        model.AccountName = await GetConfiguredAccountAsync(cryptoCode);

        // Refresh balance for the view.
        await PopulateBalance(walletClient, model, HttpContext.RequestAborted);

        if (string.IsNullOrWhiteSpace(model.DestinationAddress))
            ModelState.AddModelError(nameof(model.DestinationAddress), "Address is required.");

        if (model.Amount <= 0)
            ModelState.AddModelError(nameof(model.Amount), "Amount must be greater than zero.");

        if (model.BalanceLoadFailed)
        {
            ModelState.AddModelError(string.Empty,
                "Could not load the current spendable balance from dcrwallet. Check wallet connectivity before retrying.");
        }
        else if (model.Amount > model.SpendableBalance)
        {
            ModelState.AddModelError(nameof(model.Amount),
                $"Amount exceeds the spendable balance of account '{model.AccountName}'.");
        }

        // Validate address via dcrwallet.
        if (!string.IsNullOrWhiteSpace(model.DestinationAddress))
        {
            try
            {
                var validation = await walletClient.ValidateAddressAsync(
                    model.DestinationAddress, HttpContext.RequestAborted);
                if (validation is not { IsValid: true })
                    ModelState.AddModelError(nameof(model.DestinationAddress), "Invalid Decred address.");
            }
            catch
            {
                ModelState.AddModelError(nameof(model.DestinationAddress), "Could not validate address.");
            }
        }

        if (!ModelState.IsValid)
        {
            if (string.IsNullOrWhiteSpace(model.SubmissionToken))
                model.SubmissionToken = _sendTracker.IssueSubmissionToken();
            return View("Decred/WalletSend", model);
        }

        var submissionToken = model.SubmissionToken;
        var acquireResult = _sendTracker.TryAcquire(
            cryptoCode, model.AccountName, submissionToken, out var sendLease);
        if (acquireResult != DecredSendAcquireResult.Acquired)
        {
            var errorMessage = acquireResult == DecredSendAcquireResult.DuplicateSubmission
                ? "This send request was already submitted. Check the wallet balance and recent transactions before sending again."
                : $"A transaction is already being sent from account '{model.AccountName}'. Wait for it to finish and check the wallet balance before retrying.";
            ModelState.AddModelError(string.Empty, errorMessage);
            model.SubmissionToken = _sendTracker.IssueSubmissionToken();
            return View("Decred/WalletSend", model);
        }

        using (sendLease)
        {
            try
            {
                // sendtoaddress only spends the "default" account; sendfrom spends the
                // account the store is actually configured to receive into. Intentionally
                // do not pass RequestAborted so a client disconnect mid-send cannot drop
                // the returned txid after broadcast.
                var txid = await walletClient.SendFromAsync(
                    model.AccountName, model.DestinationAddress!, model.Amount);

                // Without a transaction ID there is nothing to show that a send happened.
                if (string.IsNullOrEmpty(txid))
                {
                    ModelState.AddModelError(string.Empty, "Send failed: the wallet returned no transaction ID.");
                    model.SubmissionToken = _sendTracker.IssueSubmissionToken();
                    return View("Decred/WalletSend", model);
                }

                _sendTracker.MarkTokenConsumed(submissionToken);
                TempData[WellKnownTempData.SuccessMessage] = $"Transaction sent. TxID: {txid}";
                return RedirectToAction(nameof(WalletSend), new { cryptoCode });
            }
            catch (JsonRpcException ex)
            {
                ModelState.AddModelError(string.Empty, $"Send failed: {ex.Message}");
                model.SubmissionToken = _sendTracker.IssueSubmissionToken();
                return View("Decred/WalletSend", model);
            }
            catch (Exception ex)
            {
                _sendTracker.MarkTokenConsumed(submissionToken);
                logger.LogWarning(ex, "Transport error sending {CryptoCode} from account {AccountName}",
                    cryptoCode, model.AccountName);
                ModelState.AddModelError(string.Empty,
                    "Could not confirm whether the transaction was broadcast due to a wallet communication error. " +
                    "Check the wallet balance and recent transactions before retrying.");
                model.SubmissionToken = _sendTracker.IssueSubmissionToken();
                return View("Decred/WalletSend", model);
            }
        }
    }

    async Task<string> GetConfiguredAccountAsync(string cryptoCode)
    {
        if (accountStore != null)
        {
            var assigned = await accountStore.GetAssignedAccountAsync(StoreData.Id, cryptoCode);
            if (!string.IsNullOrEmpty(assigned))
                return DecredPaymentPromptDetails.NormalizeAccountName(assigned);
        }
        var pmi = PaymentTypes.CHAIN.GetPaymentMethodId(cryptoCode);
        var config = StoreData.GetPaymentMethodConfig<DecredPaymentPromptDetails>(pmi, handlers);
        return DecredPaymentPromptDetails.NormalizeAccountName(config?.AccountName);
    }

    void PopulateWalletStatus(DecredStoreViewModel model)
    {
        var summary = rpcProvider.GetSummary(model.CryptoCode);
        model.WalletAvailable = summary?.WalletAvailable ?? false;
        model.Synced = summary?.Synced ?? false;
        model.WalletHeight = summary?.WalletHeight ?? 0;
        model.HeadersFetchProgress = summary?.HeadersFetchProgress;
    }

    async Task PopulateAdminWalletDetails(string cryptoCode, DecredStoreViewModel model,
        CancellationToken cancellationToken)
    {
        var walletClient = rpcProvider.GetWalletClient(cryptoCode);
        if (walletClient == null)
            return;

        await Task.WhenAll(
            FetchAccountsAndBalance(walletClient, cryptoCode, model, cancellationToken),
            FetchRecentTransactions(walletClient, cryptoCode, model, cancellationToken));
    }

    async Task FetchAccountsAndBalance(JsonRpcClient walletClient, string cryptoCode,
        DecredStoreViewModel model, CancellationToken cancellationToken)
    {
        try
        {
            var balance = await walletClient.GetBalanceAsync(cancellationToken);
            if (balance?.Balances == null)
            {
                model.BalanceLoadFailed = true;
                return;
            }

            model.AvailableAccounts = balance.Balances
                .Where(b => !string.IsNullOrEmpty(b.AccountName))
                .Select(b => new DecredAccountOption
                {
                    Name = b.AccountName!,
                    Spendable = b.Spendable,
                    Total = b.Total
                })
                .ToList();

            var active = balance.Balances.FirstOrDefault(b => b.AccountName == model.AccountName);
            if (active != null)
            {
                model.SpendableBalance = active.Spendable;
                model.TotalBalance = active.Total;
                model.UnconfirmedBalance = active.Unconfirmed;
            }
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            model.BalanceLoadFailed = true;
            logger.LogWarning(ex, "Failed to fetch {CryptoCode} accounts for settings view", cryptoCode);
        }
    }

    async Task FetchRecentTransactions(JsonRpcClient walletClient, string cryptoCode,
        DecredStoreViewModel model, CancellationToken cancellationToken)
    {
        try
        {
            var txs = await walletClient.ListTransactionsAsync(model.AccountName, 10, 0, cancellationToken);
            if (txs != null)
            {
                model.RecentTransactions = txs
                    .Where(t => !string.IsNullOrEmpty(t.TxId))
                    .OrderByDescending(t => t.Time)
                    .Take(10)
                    .ToList();
            }
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            model.RecentTransactionsLoadFailed = true;
            logger.LogWarning(ex, "Failed to fetch recent {CryptoCode} transactions for account {AccountName}",
                cryptoCode, model.AccountName);
        }
    }

    async Task PopulateBalance(JsonRpcClient walletClient, DecredWalletSendViewModel model,
        CancellationToken cancellationToken)
    {
        try
        {
            var balance = await walletClient.GetBalanceAsync(cancellationToken);
            if (balance?.Balances == null)
            {
                model.BalanceLoadFailed = true;
                return;
            }
            var account = balance.Balances.FirstOrDefault(b => b.AccountName == model.AccountName);
            model.SpendableBalance = account?.Spendable ?? 0;
            model.TotalBalance = account?.Total ?? 0;
            model.UnconfirmedBalance = account?.Unconfirmed ?? 0;
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            model.BalanceLoadFailed = true;
            logger.LogWarning(ex, "Failed to fetch {CryptoCode} wallet balance", model.CryptoCode);
        }
    }
}

public class DecredStoreViewModel
{
    public string CryptoCode { get; set; } = string.Empty;
    public bool Enabled { get; set; }
    public string AccountName { get; set; } = DecredPaymentPromptDetails.DefaultAccountName;
    public int? InvoiceSettledConfirmationThreshold { get; set; }
    public bool IsServerAdmin { get; set; }
    public bool WalletAvailable { get; set; }
    public bool Synced { get; set; }
    public long WalletHeight { get; set; }
    public float? HeadersFetchProgress { get; set; }
    public decimal SpendableBalance { get; set; }
    public decimal TotalBalance { get; set; }
    public decimal UnconfirmedBalance { get; set; }
    public bool BalanceLoadFailed { get; set; }
    public bool RecentTransactionsLoadFailed { get; set; }
    public string? GeneratedReceiveAddress { get; set; }
    public List<DecredAccountOption> AvailableAccounts { get; set; } = [];
    public List<ListTransactionsEntry> RecentTransactions { get; set; } = [];
}

public sealed record DecredAccountOption
{
    public required string Name { get; init; }
    public decimal Spendable { get; init; }
    public decimal Total { get; init; }
}

public class DecredWalletSendViewModel
{
    public string CryptoCode { get; set; } = string.Empty;
    public string AccountName { get; set; } = DecredPaymentPromptDetails.DefaultAccountName;
    public string? DestinationAddress { get; set; }
    public decimal Amount { get; set; }
    public string? SubmissionToken { get; set; }
    public decimal SpendableBalance { get; set; }
    public decimal TotalBalance { get; set; }
    public decimal UnconfirmedBalance { get; set; }
    public bool BalanceLoadFailed { get; set; }
}
