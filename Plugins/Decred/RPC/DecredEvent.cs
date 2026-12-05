namespace BTCPayServer.Plugins.Decred.RPC;

// Published by the summary updater on every poll cycle to ask the listener to
// re-check the invoices it is monitoring.
// RequestedAt is a Stopwatch timestamp taken when the re-check was requested.
public sealed record DecredEvent(string CryptoCode, long RequestedAt);
