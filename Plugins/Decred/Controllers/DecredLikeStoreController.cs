using System;
using System.Collections.Generic;
using System.Linq;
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
    readonly DecredRpcProvider _rpcProvider;
    readonly PaymentMethodHandlerDictionary _handlers;
    readonly StoreRepository _storeRepo;
    readonly IAuthorizationService _authorizationService;
    readonly ILogger<DecredLikeStoreController> _logger;

    public DecredLikeStoreController(
        DecredRpcProvider rpcProvider,
        PaymentMethodHandlerDictionary handlers,
        StoreRepository storeRepo,
        IAuthorizationService authorizationService,
        ILogger<DecredLikeStoreController> logger)
    {
        _rpcProvider = rpcProvider;
        _handlers = handlers;
        _storeRepo = storeRepo;
        _authorizationService = authorizationService;
        _logger = logger;
    }

    async Task<bool> IsServerAdminAsync() =>
        (await _authorizationService.AuthorizeAsync(User, Policies.CanModifyServerSettings)).Succeeded;

    StoreData StoreData => HttpContext.GetStoreData();

    // The route takes any crypto code, but only a chain this plugin registered
    // may be read or configured through it: saving under another code would
    // replace that payment method's own settings.
    bool IsDecredLike(string cryptoCode) =>
        _handlers.TryGetValue(PaymentTypes.CHAIN.GetPaymentMethodId(cryptoCode), out var handler) &&
        handler is DecredLikePaymentMethodHandler;

    [HttpGet("")]
    public async Task<IActionResult> GetStoreDecredLikePaymentMethod(string cryptoCode)
    {
        cryptoCode = cryptoCode.ToUpperInvariant();
        if (!IsDecredLike(cryptoCode))
            return NotFound();

        var pmi = PaymentTypes.CHAIN.GetPaymentMethodId(cryptoCode);
        var storeBlob = StoreData.GetStoreBlob();
        var enabled = !storeBlob.IsExcluded(pmi);

        var config = StoreData.GetPaymentMethodConfig<DecredPaymentPromptDetails>(pmi, _handlers)
            ?? new DecredPaymentPromptDetails();

        var isServerAdmin = await IsServerAdminAsync();
        var model = new DecredStoreViewModel
        {
            CryptoCode = cryptoCode,
            Enabled = enabled,
            AccountName = string.IsNullOrWhiteSpace(config.AccountName) ? "default" : config.AccountName,
            InvoiceSettledConfirmationThreshold = config.InvoiceSettledConfirmationThreshold,
            IsServerAdmin = isServerAdmin,
            GeneratedReceiveAddress = TempData?["DecredReceiveAddress"] as string
        };
        PopulateWalletStatus(model);
        if (isServerAdmin)
            await PopulateAdminWalletDetails(cryptoCode, model);

        return View("Decred/GetStoreDecredLikePaymentMethod", model);
    }

    [HttpPost("")]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> SetStoreDecredLikePaymentMethod(string cryptoCode,
        DecredStoreViewModel model)
    {
        cryptoCode = cryptoCode.ToUpperInvariant();
        if (!IsDecredLike(cryptoCode))
            return NotFound();

        var isServerAdmin = await IsServerAdminAsync();
        var existingAccount = GetConfiguredAccount(cryptoCode);

        // min="0" on the input is only a hint to the browser.
        if (model.InvoiceSettledConfirmationThreshold < 0)
            ModelState.AddModelError(nameof(model.InvoiceSettledConfirmationThreshold),
                "The confirmation threshold cannot be negative.");

        if (!ModelState.IsValid)
        {
            model.CryptoCode = cryptoCode;
            model.IsServerAdmin = isServerAdmin;
            if (!isServerAdmin)
                model.AccountName = existingAccount;
            PopulateWalletStatus(model);
            if (isServerAdmin)
                await PopulateAdminWalletDetails(cryptoCode, model);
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
            ? (string.IsNullOrWhiteSpace(model.AccountName) ? "default" : model.AccountName.Trim())
            : existingAccount;

        var promptDetails = new DecredPaymentPromptDetails
        {
            AccountName = accountName,
            InvoiceSettledConfirmationThreshold = model.InvoiceSettledConfirmationThreshold
        };

        StoreData.SetPaymentMethodConfig(pmi, JObject.FromObject(promptDetails));

        await _storeRepo.UpdateStore(StoreData);

        TempData[WellKnownTempData.SuccessMessage] = $"{cryptoCode} payment method updated.";
        return RedirectToAction(nameof(GetStoreDecredLikePaymentMethod),
            new { storeId = StoreData.Id, cryptoCode });
    }

    [HttpPost("accounts/create")]
    [ValidateAntiForgeryToken]
    [Authorize(Policy = Policies.CanModifyServerSettings, AuthenticationSchemes = AuthenticationSchemes.Cookie)]
    public async Task<IActionResult> CreateAccount(string cryptoCode, string newAccountName)
    {
        cryptoCode = cryptoCode.ToUpperInvariant();
        if (!IsDecredLike(cryptoCode))
            return NotFound();

        var walletClient = _rpcProvider.GetWalletClient(cryptoCode);
        if (walletClient == null)
            return NotFound();

        var trimmed = newAccountName?.Trim();
        if (string.IsNullOrWhiteSpace(trimmed))
        {
            TempData[WellKnownTempData.ErrorMessage] = "Account name is required.";
            return RedirectToAction(nameof(GetStoreDecredLikePaymentMethod),
                new { storeId = StoreData.Id, cryptoCode });
        }

        try
        {
            await walletClient.SendCommandAsync("createnewaccount", [trimmed]);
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

        return RedirectToAction(nameof(GetStoreDecredLikePaymentMethod),
            new { storeId = StoreData.Id, cryptoCode });
    }

    [HttpPost("receive")]
    [ValidateAntiForgeryToken]
    [Authorize(Policy = Policies.CanModifyServerSettings, AuthenticationSchemes = AuthenticationSchemes.Cookie)]
    public async Task<IActionResult> GenerateReceiveAddress(string cryptoCode)
    {
        cryptoCode = cryptoCode.ToUpperInvariant();
        if (!IsDecredLike(cryptoCode))
            return NotFound();

        var walletClient = _rpcProvider.GetWalletClient(cryptoCode);
        if (walletClient == null)
            return NotFound();

        var account = GetConfiguredAccount(cryptoCode);
        try
        {
            var address = await walletClient.SendCommandAsync<string>(
                "getnewaddress", [account, "ignore"]);
            if (string.IsNullOrEmpty(address))
            {
                TempData[WellKnownTempData.ErrorMessage] = "The wallet returned no address.";
            }
            else
            {
                TempData["DecredReceiveAddress"] = address;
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

        return RedirectToAction(nameof(GetStoreDecredLikePaymentMethod),
            new { storeId = StoreData.Id, cryptoCode });
    }

    // The dcrwallet instance is shared by the whole server, so sending funds is
    // restricted to server admins rather than store owners.
    [HttpGet("send")]
    [Authorize(Policy = Policies.CanModifyServerSettings, AuthenticationSchemes = AuthenticationSchemes.Cookie)]
    public async Task<IActionResult> WalletSend(string cryptoCode)
    {
        cryptoCode = cryptoCode.ToUpperInvariant();
        if (!IsDecredLike(cryptoCode))
            return NotFound();

        var walletClient = _rpcProvider.GetWalletClient(cryptoCode);
        if (walletClient == null)
            return NotFound();

        var model = new DecredWalletSendViewModel
        {
            CryptoCode = cryptoCode,
            AccountName = GetConfiguredAccount(cryptoCode)
        };
        await PopulateBalance(walletClient, model);

        return View("Decred/WalletSend", model);
    }

    [HttpPost("send")]
    [ValidateAntiForgeryToken]
    [Authorize(Policy = Policies.CanModifyServerSettings, AuthenticationSchemes = AuthenticationSchemes.Cookie)]
    public async Task<IActionResult> WalletSend(string cryptoCode, DecredWalletSendViewModel model)
    {
        cryptoCode = cryptoCode.ToUpperInvariant();
        if (!IsDecredLike(cryptoCode))
            return NotFound();

        model.CryptoCode = cryptoCode;
        // The source account comes from the store configuration, never from the form.
        model.AccountName = GetConfiguredAccount(cryptoCode);

        var walletClient = _rpcProvider.GetWalletClient(cryptoCode);
        if (walletClient == null)
            return NotFound();

        // Refresh balance for the view.
        await PopulateBalance(walletClient, model);

        if (string.IsNullOrWhiteSpace(model.DestinationAddress))
            ModelState.AddModelError(nameof(model.DestinationAddress), "Address is required.");

        if (model.Amount <= 0)
            ModelState.AddModelError(nameof(model.Amount), "Amount must be greater than zero.");

        if (model.Amount > model.SpendableBalance)
            ModelState.AddModelError(nameof(model.Amount),
                $"Amount exceeds the spendable balance of account '{model.AccountName}'.");

        // Validate address via dcrwallet.
        if (!string.IsNullOrWhiteSpace(model.DestinationAddress))
        {
            try
            {
                var validation = await walletClient.SendCommandAsync<ValidateAddressResponse>(
                    "validateaddress", new object[] { model.DestinationAddress });
                if (!validation.IsValid)
                    ModelState.AddModelError(nameof(model.DestinationAddress), "Invalid Decred address.");
            }
            catch
            {
                ModelState.AddModelError(nameof(model.DestinationAddress), "Could not validate address.");
            }
        }

        if (!ModelState.IsValid)
            return View("Decred/WalletSend", model);

        try
        {
            // sendtoaddress only spends the "default" account; sendfrom spends the
            // account the store is actually configured to receive into.
            var txid = await walletClient.SendCommandAsync<string>(
                "sendfrom", new object[] { model.AccountName, model.DestinationAddress, model.Amount });

            // Without a transaction ID there is nothing to show that a send happened.
            if (string.IsNullOrEmpty(txid))
            {
                ModelState.AddModelError(string.Empty, "Send failed: the wallet returned no transaction ID.");
                return View("Decred/WalletSend", model);
            }

            TempData[WellKnownTempData.SuccessMessage] = $"Transaction sent. TxID: {txid}";
            return RedirectToAction(nameof(WalletSend), new { cryptoCode });
        }
        catch (JsonRpcException ex)
        {
            ModelState.AddModelError(string.Empty, $"Send failed: {ex.Message}");
            return View("Decred/WalletSend", model);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Transport error sending {CryptoCode} from account {AccountName}",
                cryptoCode, model.AccountName);
            ModelState.AddModelError(string.Empty,
                "Could not confirm whether the transaction was broadcast due to a wallet communication error. " +
                "Check the wallet balance and recent transactions before retrying.");
            return View("Decred/WalletSend", model);
        }
    }

    string GetConfiguredAccount(string cryptoCode)
    {
        var pmi = PaymentTypes.CHAIN.GetPaymentMethodId(cryptoCode);
        var config = StoreData.GetPaymentMethodConfig<DecredPaymentPromptDetails>(pmi, _handlers);
        return string.IsNullOrWhiteSpace(config?.AccountName) ? "default" : config.AccountName;
    }

    void PopulateWalletStatus(DecredStoreViewModel model)
    {
        var summary = _rpcProvider.GetSummary(model.CryptoCode);
        model.WalletAvailable = summary?.WalletAvailable ?? false;
        model.Synced = summary?.Synced ?? false;
        model.WalletHeight = summary?.WalletHeight ?? 0;
        model.HeadersFetchProgress = summary?.HeadersFetchProgress;
    }

    async Task PopulateAdminWalletDetails(string cryptoCode, DecredStoreViewModel model)
    {
        var walletClient = _rpcProvider.GetWalletClient(cryptoCode);
        if (walletClient == null)
            return;

        try
        {
            var balance = await walletClient.SendCommandAsync<GetBalanceResponse>("getbalance");
            if (balance?.Balances != null)
            {
                model.AvailableAccounts = balance.Balances
                    .Where(b => !string.IsNullOrEmpty(b.AccountName))
                    .Select(b => new DecredAccountOption
                    {
                        Name = b.AccountName,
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
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Failed to fetch {CryptoCode} accounts for settings view", cryptoCode);
        }

        try
        {
            var txs = await walletClient.SendCommandAsync<ListTransactionsEntry[]>(
                "listtransactions", [model.AccountName, (object)10, (object)0]);
            if (txs != null)
            {
                model.RecentTransactions = txs
                    .Where(t => !string.IsNullOrEmpty(t.TxId))
                    .OrderByDescending(t => t.Time)
                    .Take(10)
                    .ToList();
            }
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Failed to fetch recent {CryptoCode} transactions for account {AccountName}",
                cryptoCode, model.AccountName);
        }
    }

    async Task PopulateBalance(JsonRpcClient walletClient, DecredWalletSendViewModel model)
    {
        try
        {
            var balance = await walletClient.SendCommandAsync<GetBalanceResponse>("getbalance");
            var account = balance.Balances?.FirstOrDefault(b => b.AccountName == model.AccountName);
            model.SpendableBalance = account?.Spendable ?? 0;
            model.TotalBalance = account?.Total ?? 0;
            model.UnconfirmedBalance = account?.Unconfirmed ?? 0;
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Failed to fetch {CryptoCode} wallet balance", model.CryptoCode);
        }
    }
}

public class DecredStoreViewModel
{
    public string CryptoCode { get; set; }
    public bool Enabled { get; set; }
    public string AccountName { get; set; } = "default";
    public int? InvoiceSettledConfirmationThreshold { get; set; }
    public bool IsServerAdmin { get; set; }
    public bool WalletAvailable { get; set; }
    public bool Synced { get; set; }
    public long WalletHeight { get; set; }
    public float? HeadersFetchProgress { get; set; }
    public decimal SpendableBalance { get; set; }
    public decimal TotalBalance { get; set; }
    public decimal UnconfirmedBalance { get; set; }
    public string GeneratedReceiveAddress { get; set; }
    public List<DecredAccountOption> AvailableAccounts { get; set; } = [];
    public List<ListTransactionsEntry> RecentTransactions { get; set; } = [];
}

public class DecredAccountOption
{
    public string Name { get; set; }
    public decimal Spendable { get; set; }
    public decimal Total { get; set; }
}

public class DecredWalletSendViewModel
{
    public string CryptoCode { get; set; }
    public string AccountName { get; set; } = "default";
    public string DestinationAddress { get; set; }
    public decimal Amount { get; set; }
    public decimal SpendableBalance { get; set; }
    public decimal TotalBalance { get; set; }
    public decimal UnconfirmedBalance { get; set; }
}
