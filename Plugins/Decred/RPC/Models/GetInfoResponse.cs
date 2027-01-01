using Newtonsoft.Json;

namespace BTCPayServer.Plugins.Decred.RPC.Models;

public class WalletGetInfoResponse
{
    [JsonProperty("version")]
    public long Version { get; set; }

    [JsonProperty("blocks")]
    public long Blocks { get; set; }

    [JsonProperty("balance")]
    public decimal Balance { get; set; }

    [JsonProperty("txfee")]
    public decimal TxFee { get; set; }
}

public class SyncStatusResponse
{
    [JsonProperty("synced")]
    public bool Synced { get; set; }

    [JsonProperty("initialblockdownload")]
    public bool InitialBlockDownload { get; set; }

    [JsonProperty("headersfetchprogress")]
    public float HeadersFetchProgress { get; set; }
}

public class WalletInfoResponse
{
    [JsonProperty("daemonconnected")]
    public bool DaemonConnected { get; set; }

    [JsonProperty("spv")]
    public bool Spv { get; set; }

    [JsonProperty("unlocked")]
    public bool Unlocked { get; set; }

    // dcrwallet omits "cointype" (omitempty on 0) for watching-only wallets and
    // reports a non-zero coin type (e.g. 20/42 mainnet, 1/11 testnet3, 1/115
    // simnet, 1 regnet) for hot wallets even while locked.
    [JsonProperty("cointype")]
    public uint? CoinType { get; set; }

    [JsonProperty("txfee")]
    public decimal TxFee { get; set; }

    [JsonIgnore]
    public bool IsWatchingOnly => !Unlocked && (CoinType ?? 0) == 0;
}
