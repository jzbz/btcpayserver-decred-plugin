using System.Threading;
using System.Threading.Tasks;
using BTCPayServer.Plugins.Decred.RPC.Models;

namespace BTCPayServer.Plugins.Decred.RPC;

public static class DecredWalletRpcExtensions
{
    public static Task<WalletGetInfoResponse?> GetInfoAsync(
        this JsonRpcClient client, CancellationToken cancellationToken = default) =>
        client.SendCommandAsync<WalletGetInfoResponse>("getinfo", cancellationToken: cancellationToken);

    public static Task<SyncStatusResponse?> SyncStatusAsync(
        this JsonRpcClient client, CancellationToken cancellationToken = default) =>
        client.SendCommandAsync<SyncStatusResponse>("syncstatus", cancellationToken: cancellationToken);

    public static Task<WalletInfoResponse?> GetWalletInfoAsync(
        this JsonRpcClient client, CancellationToken cancellationToken = default) =>
        client.SendCommandAsync<WalletInfoResponse>("walletinfo", cancellationToken: cancellationToken);

    public static Task<GetBalanceResponse?> GetBalanceAsync(
        this JsonRpcClient client, CancellationToken cancellationToken = default) =>
        client.SendCommandAsync<GetBalanceResponse>("getbalance", cancellationToken: cancellationToken);

    public static Task<ListTransactionsEntry[]?> ListTransactionsAsync(
        this JsonRpcClient client, string account, int count, int from = 0,
        CancellationToken cancellationToken = default) =>
        client.SendCommandAsync<ListTransactionsEntry[]>(
            "listtransactions", [account, (object)count, (object)from], cancellationToken);

    public static Task<ListTransactionsEntry[]?> ListAddressTransactionsAsync(
        this JsonRpcClient client, string[] addresses, CancellationToken cancellationToken = default) =>
        client.SendCommandAsync<ListTransactionsEntry[]>(
            "listaddresstransactions", [addresses], cancellationToken);

    public static Task CreateNewAccountAsync(
        this JsonRpcClient client, string accountName, CancellationToken cancellationToken = default) =>
        client.SendCommandAsync("createnewaccount", [accountName], cancellationToken);

    public static Task ImportXpubAsync(
        this JsonRpcClient client, string accountName, string extendedPublicKey,
        CancellationToken cancellationToken = default) =>
        client.SendCommandAsync("importxpub", [accountName, extendedPublicKey], cancellationToken);

    public static Task<string?> GetNewAddressAsync(
        this JsonRpcClient client, string accountName, string gapPolicy = "ignore",
        CancellationToken cancellationToken = default) =>
        client.SendCommandAsync<string>("getnewaddress", [accountName, gapPolicy], cancellationToken);

    public static Task<ValidateAddressResponse?> ValidateAddressAsync(
        this JsonRpcClient client, string address, CancellationToken cancellationToken = default) =>
        client.SendCommandAsync<ValidateAddressResponse>("validateaddress", [address], cancellationToken);

    public static Task<string?> SendFromAsync(
        this JsonRpcClient client, string accountName, string destinationAddress, decimal amount,
        CancellationToken cancellationToken = default) =>
        client.SendCommandAsync<string>("sendfrom", [accountName, destinationAddress, amount], cancellationToken);
}
