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
public class DecredLikeStoreController : Controller
{
    const string ReceiveAddressTempDataKeyPrefix = "DecredReceiveAddress";
    const decimal MinAtomAmount = 0.00000001m;

    readonly DecredRpcProvider _rpcProvider;
    readonly PaymentMethodHandlerDictionary _handlers;
    readonly StoreRepository _storeRepo;
    readonly IAuthorizationService _authorizationService;
    readonly ILogger<DecredLikeStoreController> _logger;
    readonly IDecredAccountAssignmentStore? _accountStore;
    readonly DecredSendTracker _sendTracker;
    readonly Func<StoreData, Task>? _updateStoreOverride;

    public DecredLikeStoreController(
        DecredRpcProvider rpcProvider,
        PaymentMethodHandlerDictionary handlers,
        StoreRepository storeRepo,
        IAuthorizationService authorizationService,
        ILogger<DecredLikeStoreController> logger,
        IDecredAccountAssignmentStore? accountStore = null,
        DecredSendTracker? sendTracker = null)
        : this(rpcProvider, handlers, storeRepo, authorizationService, logger, accountStore, sendTracker, null)
    {
    }

    internal DecredLikeStoreController(
        DecredRpcProvider rpcProvider,
        PaymentMethodHandlerDictionary handlers,
        StoreRepository storeRepo,
        IAuthorizationService authorizationService,
        ILogger<DecredLikeStoreController> logger,
        IDecredAccountAssignmentStore? accountStore,
        DecredSendTracker? sendTracker,
        Func<StoreData, Task>? updateStoreOverride)
    {
        _rpcProvider = rpcProvider;
        _handlers = handlers;
        _storeRepo = storeRepo;
        _authorizationService = authorizationService;
        _logger = logger;
        _accountStore = accountStore;
        _sendTracker = sendTracker ?? new DecredSendTracker();
        _updateStoreOverride = updateStoreOverride;
    }

    internal static string GetReceiveAddressTempDataKey(string storeId, string cryptoCode) =>
        $"{ReceiveAddressTempDataKeyPrefix}:{storeId}:{cryptoCode.ToUpperInvariant()}";

    async Task<bool> IsServerAdminAsync() =>
        (await _authorizationService.AuthorizeAsync(User, Policies.CanModifyServerSettings)).Succeeded;

    StoreData StoreData => HttpContext.GetStoreData();

    Task SaveStoreAsync(StoreData store) =>
        _updateStoreOverride != null ? _updateStoreOverride(store) : _storeRepo.UpdateStore(store);

    // The route takes any crypto code, but only a chain this plugin registered
    // may be read or configured through it: saving under another code would
    // replace that payment method's own settings.
    bool TryResolveCryptoCode(string cryptoCode, out string normalized)
    {
        normalized = cryptoCode.ToUpperInvariant();
        return _handlers.TryGetValue(PaymentTypes.CHAIN.GetPaymentMethodId(normalized), out var handler) &&
               handler is DecredLikePaymentMethodHandler;
    }

    bool TryResolveWalletClient(string cryptoCode, out string normalized, [NotNullWhen(true)] out JsonRpcClient? walletClient)
    {
        walletClient = null;
        if (!TryResolveCryptoCode(cryptoCode, out normalized))
            return false;

        walletClient = _rpcProvider.GetWalletClient(normalized);
        return walletClient != null;
    }

    IActionResult RedirectToSettings(string cryptoCode) =>
        RedirectToAction(nameof(GetStoreDecredLikePaymentMethod),
            new { storeId = StoreData.Id, cryptoCode });

    bool IsWatchingOnly(string cryptoCode) =>
        _rpcProvider.GetSummary(cryptoCode)?.IsWatchingOnly ?? false;

    [HttpGet("")]
    public async Task<IActionResult> GetStoreDecredLikePaymentMethod(string cryptoCode)
    {
        if (!TryResolveCryptoCode(cryptoCode, out cryptoCode))
            return NotFound();

        var pmi = PaymentTypes.CHAIN.GetPaymentMethodId(cryptoCode);
        var enabled = StoreData.GetPaymentMethodConfig(pmi, onlyEnabled: true) != null;
        var config = StoreData.GetPaymentMethodConfig<DecredPaymentPromptDetails>(pmi, _handlers)
            ?? new DecredPaymentPromptDetails();

        var isServerAdmin = await IsServerAdminAsync();
        var (assignedOrExisting, _) = await GetAssignedOrExistingAccountAsync(cryptoCode);
        var configuredAccount = DecredPaymentPromptDetails.NormalizeAccountName(assignedOrExisting);
        var tempDataKey = GetReceiveAddressTempDataKey(StoreData.Id, cryptoCode);

        var model = new DecredStoreViewModel
        {
            CryptoCode = cryptoCode,
            Enabled = enabled,
            AccountName = configuredAccount,
            HasAssignedAccount = assignedOrExisting != null,
            InvoiceSettledConfirmationThreshold = config.InvoiceSettledConfirmationThreshold,
            IsServerAdmin = isServerAdmin,
            GeneratedReceiveAddress = TempData?[tempDataKey] as string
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
        var (existingAccount, hasAuthoritativeAssignment) = await GetAssignedOrExistingAccountAsync(cryptoCode);

        // min="1" on the input is only a hint to the browser.
        if (model.InvoiceSettledConfirmationThreshold < 1)
            ModelState.AddModelError(nameof(model.InvoiceSettledConfirmationThreshold),
                "The confirmation threshold must be at least 1.");

        // Non-admin store owners cannot self-attach an unassigned store to the
        // shared dcrwallet "default" account.
        if (!isServerAdmin && existingAccount == null)
        {
            ModelState.AddModelError(string.Empty,
                "A server administrator must assign a Decred wallet account to this store before enabling Decred payments.");
        }

        if (!ModelState.IsValid)
        {
            model.CryptoCode = cryptoCode;
            model.IsServerAdmin = isServerAdmin;
            model.HasAssignedAccount = existingAccount != null;
            if (!isServerAdmin)
                model.AccountName = DecredPaymentPromptDetails.NormalizeAccountName(existingAccount);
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
            : existingAccount!;

        var promptDetails = new DecredPaymentPromptDetails
        {
            AccountName = accountName,
            InvoiceSettledConfirmationThreshold = model.InvoiceSettledConfirmationThreshold
        };

        StoreData.SetPaymentMethodConfig(pmi, JObject.FromObject(promptDetails));

        await SaveStoreAsync(StoreData);

        if (_accountStore != null && (isServerAdmin || !hasAuthoritativeAssignment))
            await _accountStore.SetAssignedAccountAsync(StoreData.Id, cryptoCode, accountName);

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

        if (IsWatchingOnly(cryptoCode))
        {
            TempData[WellKnownTempData.ErrorMessage] =
                "Cannot create seed-derived accounts on a watch-only wallet. Import an account extended public key (dpub) instead.";
            return RedirectToSettings(cryptoCode);
        }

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
            _logger.LogWarning(ex, "Transport error creating {CryptoCode} wallet account {AccountName}",
                cryptoCode, trimmed);
            TempData[WellKnownTempData.ErrorMessage] = "Could not reach the wallet to create the account.";
        }

        return RedirectToSettings(cryptoCode);
    }

    [HttpPost("accounts/import-xpub")]
    [ValidateAntiForgeryToken]
    [Authorize(Policy = Policies.CanModifyServerSettings, AuthenticationSchemes = AuthenticationSchemes.Cookie)]
    public async Task<IActionResult> ImportXpubAccount(
        string cryptoCode, string? xpubAccountName, string? extendedPublicKey)
    {
        if (!TryResolveWalletClient(cryptoCode, out cryptoCode, out var walletClient))
            return NotFound();

        var trimmedName = xpubAccountName?.Trim();
        if (string.IsNullOrWhiteSpace(trimmedName))
        {
            TempData[WellKnownTempData.ErrorMessage] = "Account name is required.";
            return RedirectToSettings(cryptoCode);
        }

        if (string.Equals(trimmedName, "imported", StringComparison.Ordinal))
        {
            TempData[WellKnownTempData.ErrorMessage] = "Account name 'imported' is reserved by dcrwallet.";
            return RedirectToSettings(cryptoCode);
        }

        if (!DecredExtendedKeyValidator.TryValidatePublicKey(extendedPublicKey, out var keyError))
        {
            TempData[WellKnownTempData.ErrorMessage] = keyError;
            return RedirectToSettings(cryptoCode);
        }

        try
        {
            await walletClient.ImportXpubAsync(trimmedName, extendedPublicKey!.Trim());
            TempData[WellKnownTempData.SuccessMessage] =
                $"Imported watch-only account '{trimmedName}'. Fresh accounts can receive payments immediately; " +
                "if this key already has prior transactions, run 'dcrctl --wallet rescanwallet' to scan historical blocks.";
        }
        catch (JsonRpcException ex)
        {
            TempData[WellKnownTempData.ErrorMessage] = $"Failed to import watch-only account: {ex.Message}";
        }
        catch (Exception ex)
        {
            // Never log the extended key string in case a user mistyped sensitive data.
            _logger.LogWarning(ex, "Transport error importing {CryptoCode} watch-only account {AccountName}",
                cryptoCode, trimmedName);
            TempData[WellKnownTempData.ErrorMessage] = "Could not reach the wallet to import the watch-only account.";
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
                TempData[GetReceiveAddressTempDataKey(StoreData.Id, cryptoCode)] = address;
                TempData[WellKnownTempData.SuccessMessage] = $"Generated receive address in account '{account}'.";
            }
        }
        catch (JsonRpcException ex)
        {
            TempData[WellKnownTempData.ErrorMessage] = $"Failed to generate address: {ex.Message}";
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Transport error generating {CryptoCode} receive address", cryptoCode);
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

        if (IsWatchingOnly(cryptoCode))
        {
            TempData[WellKnownTempData.ErrorMessage] =
                "Sending is disabled because the connected Decred wallet is watch-only (no private keys). Spend funds from your external or hardware wallet.";
            return RedirectToSettings(cryptoCode);
        }

        var accountName = await GetConfiguredAccountAsync(cryptoCode);
        var model = new DecredWalletSendViewModel
        {
            CryptoCode = cryptoCode,
            AccountName = accountName,
            ExpectedAccountName = accountName,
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

        if (IsWatchingOnly(cryptoCode))
        {
            TempData[WellKnownTempData.ErrorMessage] =
                "Sending is disabled because the connected Decred wallet is watch-only (no private keys). Spend funds from your external or hardware wallet.";
            return RedirectToSettings(cryptoCode);
        }

        model.CryptoCode = cryptoCode;
        // The source account comes from the store configuration, never from the form.
        var currentAccount = await GetConfiguredAccountAsync(cryptoCode);
        model.AccountName = currentAccount;

        // Guard against an account reassignment in another tab between GET and POST.
        if (!string.IsNullOrWhiteSpace(model.ExpectedAccountName) &&
            !string.Equals(model.ExpectedAccountName.Trim(), currentAccount, StringComparison.Ordinal))
        {
            ModelState.AddModelError(string.Empty,
                $"The store's assigned Decred account changed from '{model.ExpectedAccountName.Trim()}' to '{currentAccount}' while this page was open. Review the updated balance and retry.");
        }
        ModelState.Remove(nameof(model.ExpectedAccountName));
        model.ExpectedAccountName = currentAccount;

        model.DestinationAddress = model.DestinationAddress?.Trim();
        var hasAddress = !string.IsNullOrWhiteSpace(model.DestinationAddress);

        // Refresh balance and validate destination address concurrently.
        var balanceTask = PopulateBalance(walletClient, model, HttpContext.RequestAborted);
        var validateTask = hasAddress
            ? ValidateDestinationAddressAsync(walletClient, model.DestinationAddress!, HttpContext.RequestAborted)
            : Task.FromResult<string?>(null);
        await Task.WhenAll(balanceTask, validateTask);

        if (!hasAddress)
        {
            ModelState.AddModelError(nameof(model.DestinationAddress), "Address is required.");
        }
        else if (await validateTask is { } addressError)
        {
            ModelState.AddModelError(nameof(model.DestinationAddress), addressError);
        }

        if (model.Amount <= 0)
        {
            ModelState.AddModelError(nameof(model.Amount), "Amount must be greater than zero.");
        }
        else if (model.Amount < MinAtomAmount || decimal.Round(model.Amount, 8) != model.Amount)
        {
            ModelState.AddModelError(nameof(model.Amount),
                "Amount supports at most 8 decimal places (minimum 0.00000001 DCR).");
        }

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

        if (!ModelState.IsValid)
        {
            if (string.IsNullOrWhiteSpace(model.SubmissionToken))
                RotateSubmissionToken(model);
            return View("Decred/WalletSend", model);
        }

        var submissionToken = model.SubmissionToken;
        var acquireResult = _sendTracker.TryAcquire(
            cryptoCode, model.AccountName, submissionToken, out var sendLease);
        if (acquireResult != DecredSendAcquireResult.Acquired)
        {
            var errorMessage = acquireResult switch
            {
                DecredSendAcquireResult.DuplicateSubmission =>
                    "This send request was already submitted. Check the wallet balance and recent transactions before sending again.",
                DecredSendAcquireResult.MissingToken =>
                    "Missing send form token. Reload the page and check recent transactions before retrying.",
                _ =>
                    $"A transaction is already being sent from account '{model.AccountName}'. Wait for it to finish and check the wallet balance before retrying."
            };
            ModelState.AddModelError(string.Empty, errorMessage);
            RotateSubmissionToken(model);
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

                // An empty txid after an HTTP 200 sendfrom is ambiguous (wallet or proxy
                // may still have broadcast), so consume the token and warn before retry.
                if (string.IsNullOrEmpty(txid))
                {
                    _sendTracker.MarkTokenConsumed(submissionToken);
                    ModelState.AddModelError(string.Empty,
                        "Could not confirm whether the transaction was broadcast because the wallet returned no transaction ID. " +
                        "Check the wallet balance and recent transactions before retrying.");
                    RotateSubmissionToken(model);
                    return View("Decred/WalletSend", model);
                }

                _sendTracker.MarkTokenConsumed(submissionToken);
                TempData[WellKnownTempData.SuccessMessage] = $"Transaction sent. TxID: {txid}";
                return RedirectToAction(nameof(WalletSend), new { cryptoCode });
            }
            catch (JsonRpcException ex) when (ex.IsRpcError)
            {
                // Explicit structured JSON-RPC error from dcrwallet (not a proxy/transport failure).
                ModelState.AddModelError(string.Empty, $"Send failed: {ex.Message}");
                RotateSubmissionToken(model);
                return View("Decred/WalletSend", model);
            }
            catch (Exception ex)
            {
                // Transport, timeout, proxy 502/504, malformed/truncated, or oversized responses
                // may occur after broadcast; consume the token so retries cannot double-spend.
                _sendTracker.MarkTokenConsumed(submissionToken);
                _logger.LogWarning(ex, "Ambiguous error sending {CryptoCode} from account {AccountName}",
                    cryptoCode, model.AccountName);
                ModelState.AddModelError(string.Empty,
                    "Could not confirm whether the transaction was broadcast due to a wallet communication error. " +
                    "Check the wallet balance and recent transactions before retrying.");
                RotateSubmissionToken(model);
                return View("Decred/WalletSend", model);
            }
        }
    }

    void RotateSubmissionToken(DecredWalletSendViewModel model)
    {
        ModelState.Remove(nameof(model.SubmissionToken));
        model.SubmissionToken = _sendTracker.IssueSubmissionToken();
    }

    static async Task<string?> ValidateDestinationAddressAsync(
        JsonRpcClient walletClient, string destinationAddress, CancellationToken cancellationToken)
    {
        try
        {
            var validation = await walletClient.ValidateAddressAsync(destinationAddress, cancellationToken);
            return validation is { IsValid: true } ? null : "Invalid Decred address.";
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            return "Could not validate address.";
        }
    }

    async Task<(string? AccountName, bool HasAuthoritativeAssignment)> GetAssignedOrExistingAccountAsync(
        string cryptoCode)
    {
        if (_accountStore != null)
        {
            var assigned = await _accountStore.GetAssignedAccountAsync(StoreData.Id, cryptoCode);
            if (!string.IsNullOrEmpty(assigned))
                return (DecredPaymentPromptDetails.NormalizeAccountName(assigned), true);
        }

        var pmi = PaymentTypes.CHAIN.GetPaymentMethodId(cryptoCode);
        var config = StoreData.GetPaymentMethodConfig<DecredPaymentPromptDetails>(pmi, _handlers);
        if (config != null)
            return (DecredPaymentPromptDetails.NormalizeAccountName(config.AccountName), false);

        return (null, false);
    }

    async Task<string> GetConfiguredAccountAsync(string cryptoCode)
    {
        var (account, _) = await GetAssignedOrExistingAccountAsync(cryptoCode);
        return DecredPaymentPromptDetails.NormalizeAccountName(account);
    }

    void PopulateWalletStatus(DecredStoreViewModel model)
    {
        var summary = _rpcProvider.GetSummary(model.CryptoCode);
        model.WalletAvailable = summary?.WalletAvailable ?? false;
        model.Synced = summary?.Synced ?? false;
        model.WalletHeight = summary?.WalletHeight ?? 0;
        model.HeadersFetchProgress = summary?.HeadersFetchProgress;
        model.IsWatchingOnly = summary?.IsWatchingOnly ?? false;
    }

    async Task PopulateAdminWalletDetails(string cryptoCode, DecredStoreViewModel model,
        CancellationToken cancellationToken)
    {
        var walletClient = _rpcProvider.GetWalletClient(cryptoCode);
        if (walletClient == null)
            return;

        await Task.WhenAll(
            FetchAccountsAndBalance(walletClient, cryptoCode, model, cancellationToken),
            FetchRecentTransactions(walletClient, cryptoCode, model, cancellationToken));
    }

    static bool TryProjectAccountBalance(
        GetBalanceResponse? balance,
        string accountName,
        out decimal spendable,
        out decimal total,
        out decimal unconfirmed)
    {
        spendable = 0;
        total = 0;
        unconfirmed = 0;
        if (balance?.Balances == null)
            return false;

        var active = balance.Balances.FirstOrDefault(b => b.AccountName == accountName);
        if (active != null)
        {
            spendable = active.Spendable;
            total = active.Total;
            unconfirmed = active.Unconfirmed;
        }
        return true;
    }

    async Task FetchAccountsAndBalance(JsonRpcClient walletClient, string cryptoCode,
        DecredStoreViewModel model, CancellationToken cancellationToken)
    {
        try
        {
            var balance = await walletClient.GetBalanceAsync(cancellationToken);
            if (!TryProjectAccountBalance(balance, model.AccountName, out var spendable, out var total, out var unconfirmed))
            {
                model.BalanceLoadFailed = true;
                return;
            }

            model.AvailableAccounts = balance!.Balances!
                .Where(b => !string.IsNullOrEmpty(b.AccountName))
                .Select(b => new DecredAccountOption
                {
                    Name = b.AccountName!,
                    Spendable = b.Spendable,
                    Total = b.Total
                })
                .ToList();

            model.SpendableBalance = spendable;
            model.TotalBalance = total;
            model.UnconfirmedBalance = unconfirmed;
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            model.BalanceLoadFailed = true;
            _logger.LogWarning(ex, "Failed to fetch {CryptoCode} accounts for settings view", cryptoCode);
        }
    }

    async Task FetchRecentTransactions(JsonRpcClient walletClient, string cryptoCode,
        DecredStoreViewModel model, CancellationToken cancellationToken)
    {
        try
        {
            var txs = await walletClient.ListTransactionsAsync(model.AccountName, 10, 0, cancellationToken);
            if (txs == null)
            {
                model.RecentTransactionsLoadFailed = true;
                return;
            }

            model.RecentTransactions = txs
                .Where(t => !string.IsNullOrEmpty(t.TxId))
                .OrderByDescending(t => t.Time)
                .Take(10)
                .ToList();
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            model.RecentTransactionsLoadFailed = true;
            _logger.LogWarning(ex, "Failed to fetch recent {CryptoCode} transactions for account {AccountName}",
                cryptoCode, model.AccountName);
        }
    }

    async Task PopulateBalance(JsonRpcClient walletClient, DecredWalletSendViewModel model,
        CancellationToken cancellationToken)
    {
        try
        {
            var balance = await walletClient.GetBalanceAsync(cancellationToken);
            if (!TryProjectAccountBalance(balance, model.AccountName, out var spendable, out var total, out var unconfirmed))
            {
                model.BalanceLoadFailed = true;
                return;
            }

            model.SpendableBalance = spendable;
            model.TotalBalance = total;
            model.UnconfirmedBalance = unconfirmed;
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            model.BalanceLoadFailed = true;
            _logger.LogWarning(ex, "Failed to fetch {CryptoCode} wallet balance", model.CryptoCode);
        }
    }
}

public class DecredStoreViewModel
{
    public string CryptoCode { get; set; } = string.Empty;
    public bool Enabled { get; set; }
    public string AccountName { get; set; } = DecredPaymentPromptDetails.DefaultAccountName;
    public bool HasAssignedAccount { get; set; }
    public int? InvoiceSettledConfirmationThreshold { get; set; }
    public bool IsServerAdmin { get; set; }
    public bool WalletAvailable { get; set; }
    public bool Synced { get; set; }
    public bool IsWatchingOnly { get; set; }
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
    public string? ExpectedAccountName { get; set; }
    public decimal SpendableBalance { get; set; }
    public decimal TotalBalance { get; set; }
    public decimal UnconfirmedBalance { get; set; }
    public bool BalanceLoadFailed { get; set; }
    public string? DestinationAddress { get; set; }
    public decimal Amount { get; set; }
    public string? SubmissionToken { get; set; }
}
