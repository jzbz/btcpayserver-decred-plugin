# BTCPay Server Decred Plugin

A [BTCPay Server](https://github.com/btcpayserver/btcpayserver) plugin by the [Decred project](https://github.com/decred) that enables receiving payments via [Decred](https://decred.org/).

The plugin talks directly to `dcrwallet` (in SPV mode) via JSON-RPC — no `dcrd` node, NBitcoin, or NBXplorer required.

## Features

- **Direct SPV wallet integration:** polls `dcrwallet` for sync status, block height, and incoming payments, reconciling confirmations as well as evicted or conflicted transactions.
- **Native BTCPay v2 UI:** store wallet overview with live sync progress bar, spendable/total/unconfirmed balances, QR code receive panel (`Address` and `decred:` payment link tabs), send form with a `Max` spendable helper, recent account transactions with block explorer links, and invoice payment details.
- **Per-store accounts & admin isolation:** server administrators can create `dcrwallet` accounts, assign an account per store, generate receive addresses, inspect recent transactions, and send funds; non-admin store owners can enable/disable DCR payments and configure confirmation thresholds without accessing the shared wallet.
- **Rates & block explorer:** defaults to Kraken `DCR/USD` rate rules and links transactions to `dcrdata.decred.org` (mainnet) or `testnet.dcrdata.org` (non-mainnet).

## Deployment

If you don't have BTCPay Server yet, follow the [official deployment guide](https://docs.btcpayserver.org/Docker/) to set it up with Docker.

If you already run BTCPay Server via [btcpayserver-docker](https://github.com/btcpayserver/btcpayserver-docker):

1. SSH into your BTCPay Server host.

2. Create the wallet. This only needs to be done once:

   ```bash
   cd "$BTCPAY_BASE_DIRECTORY/btcpayserver-docker"
   docker run -it --rm -v generated_dcr_wallet:/root/.dcrwallet \
     "${BTCPAY_DCR_IMAGE:-ghcr.io/decred/decred:2.1.7}" dcrwallet --create
   ```

   Set a passphrase and **save the seed phrase** — this is the wallet backup. To restore an existing wallet, answer "yes" when asked if you have an existing seed.

   Each invoice reserves a fresh address past the wallet's gap limit, so when restoring from seed pass a raised gap limit (the compose fragment runs the wallet with `--gaplimit=200`) or funds received on later addresses will not be discovered.

3. Configure credentials and start the wallet. The wallet passphrase (and any custom RPC credentials) must be written to the deployment's `.env` file — not just exported — so `dcrwallet` can unlock on every start. `btcpay-setup.sh` persists only its own known variables, but it re-reads `$BTCPAY_BASE_DIRECTORY/.env` on every (re)start:

   ```bash
   cat <<'EOF' >> "$BTCPAY_BASE_DIRECTORY/.env"
   BTCPAY_DCR_WALLET_PASSPHRASE=your-wallet-passphrase
   BTCPAY_DCR_RPC_USERNAME=btcpay
   BTCPAY_DCR_RPC_PASSWORD=change-me-to-a-strong-password
   EOF
   export BTCPAYGEN_CRYPTO2=dcr
   . btcpay-setup.sh -i
   ```

   Use the exact passphrase you set in step 2, and avoid `$`, backticks, or quotes in `.env` values (they break shell/compose interpolation). The container entrypoint writes the RPC credentials and wallet passphrase into a `0600` config file so secrets are never passed on the command line.

   This starts a `dcrwallet` container in SPV mode alongside your existing stack and syncs headers and blocks from the Decred P2P network.

   By default this pulls the official `ghcr.io/decred/decred:2.1.7` image. To use a different build (e.g. a fork's image), `export BTCPAY_DCR_IMAGE=ghcr.io/<owner>/decred:2.1.7` before running setup — it is also honored by the wallet-creation command above.

4. Install the plugin from your BTCPay Server admin panel under **Server Settings > Plugins**. Search for "Decred" and click **Install**.

5. Open **Wallets > Decred** in your store's sidebar to check the sync status, enable DCR payments, and optionally create or assign a dedicated `dcrwallet` account for the store. Once `dcrwallet` is synced, the store is ready to accept DCR.

6. Create an invoice and select Decred as the payment method. Server administrators can use the **Receive** and **Send** actions on the **Wallets > Decred** page (or **Wallets > Decred > Send**) to manage wallet funds.

### Manual deployment

If you are not using `btcpayserver-docker`, you need:

- BTCPay Server >= 2.4.7 (the version the plugin is built against)
- A running `dcrwallet` instance (SPV mode recommended: `dcrwallet --spv`)

Set these environment variables on your BTCPay Server instance:

| Variable | Description | Example |
|---|---|---|
| `BTCPAY_DCR_WALLET_URI` | `dcrwallet` JSON-RPC endpoint (`https://` required when pinning a cert) | `https://dcrwallet:9110` |
| `BTCPAY_DCR_RPC_USERNAME` | RPC username | `btcpay` |
| `BTCPAY_DCR_RPC_PASSWORD` | RPC password (required in `.env` for Docker compose; no default) | `strong-rpc-password` |
| `BTCPAY_DCR_RPC_CERT` | Optional path to `dcrwallet`'s `rpc.cert`; pins TLS validation to that certificate (fails closed if missing or paired with a non-`https://` URI) | `/etc/dcrwallet/rpc.cert` |

Then install the plugin DLL by placing it in BTCPay Server's `Plugins` directory and restarting.

## Using dcrctl

The Docker container includes `dcrctl` for direct wallet management. Run commands via `docker exec` (substituting your configured `BTCPAY_DCR_RPC_USERNAME` and `BTCPAY_DCR_RPC_PASSWORD`):

```bash
# Shorthand for running dcrctl against dcrwallet
alias dcrctl-wallet="docker exec btcpayserver_dcrwallet dcrctl --wallet --rpcuser=btcpay --rpcpass=your-rpc-password"
```

Common commands:

```bash
# Check wallet balance
dcrctl-wallet getbalance

# Get a new receiving address
dcrctl-wallet getnewaddress

# List recent transactions
dcrctl-wallet listtransactions

# Rescan the blockchain (e.g. after importing keys or if transactions are missing)
dcrctl-wallet rescanwallet
```

## Docker image

The Docker image (`Dockerfile.decred`, based on `debian:trixie-slim`) packages `dcrwallet` and `dcrctl` from official Decred releases (`2.1.7`), verifying both the release manifest PGP signature (`decred-release-key.asc`) and SHA-256 checksums before extracting binaries.

- `docker-entrypoint.sh` writes runtime RPC credentials and wallet unlock settings to a `0600` config file instead of passing secrets via command-line arguments.
- `docker-fragment/` contains the Compose fragments and crypto definition entry for `btcpayserver-docker` (`decred.yml`, `opt-decred-expose.yml`, and `crypto-definitions-entry.json`).

## Development

### Prerequisites

- .NET 10 SDK

### Building and running unit tests

```bash
git clone --recursive https://github.com/decred/btcpayserver-decred-plugin.git
cd btcpayserver-decred-plugin

# Build the plugin, unit tests, and integration harness
dotnet build btcpay-decred-plugin.sln -c Release

# Run the offline unit test suite (no external node or database required)
dotnet run --no-build --project UnitTests/BTCPayServer.Plugins.Decred.UnitTests.csproj -c Release
```

If a .NET 10 SDK reports `NETSDK1226: Prune Package data not found` while restoring the `btcpayserver` submodule, pass `-p:AllowMissingPrunePackageData=true` to `dotnet build` / `dotnet run`.

GitHub Actions (`.github/workflows/dotnet.yml`) runs the full solution build and unit test suite automatically on pushes and pull requests.

### Testing with the dcrdex simnet harness

```bash
# Start the harness (requires dcrd, dcrwallet, dcrctl in PATH)
cd /path/to/dcrdex/dex/testing/dcr && bash harness.sh

# In another terminal, run the RPC integration tests
cd btcpayserver-decred-plugin
dotnet run --project Tests/HarnessTest.csproj
```

For full end-to-end testing (running BTCPay Server with the plugin, creating invoices, testing receive/send/account management, and verifying payments), see [docs/e2e-testing.md](docs/e2e-testing.md).

## License

[MIT](LICENSE.md)
