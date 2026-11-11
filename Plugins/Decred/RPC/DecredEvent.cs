namespace BTCPayServer.Plugins.Decred.RPC;

// Published by the summary updater on every poll cycle to ask the listener to
// re-check the invoices it is monitoring.
public class DecredEvent
{
    public string CryptoCode { get; set; }

    // Stopwatch timestamp taken when the re-check was requested.
    public long RequestedAt { get; set; }
}
