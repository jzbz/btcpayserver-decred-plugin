# BTCPay Server Decred Plugin

A [BTCPay Server](https://github.com/btcpayserver/btcpayserver) plugin by the [Decred project](https://github.com/decred) that enables receiving payments via [Decred](https://decred.org/).

The plugin talks directly to `dcrwallet` (in SPV mode) via JSON-RPC — no `dcrd` node, NBitcoin, or NBXplorer required.

## Features

- **Direct SPV wallet integration:** polls `dcrwallet` for sync status, block height, and incoming payments, reconciling confirmations as well as evicted or conflicted transactions.
- **Watch-only (`dpub`) mode & BIP-39 / hardware wallet support:** works with `dcrwallet --createwatchingonly` (zero private keys on the server — accepts any account-level `dpub` / `tpub` from a 24-word BIP-39 wallet, hardware wallet, or Decrediton) and supports importing additional per-store `dpub` watch-only accounts directly from the admin UI. Watch-only mode is detected automatically, hiding hot-wallet `Send` and seed-account creation actions.
- **Native BTCPay v2 UI:** store wallet overview with live sync progress bar, confirmed/spendable/total/unconfirmed balances, QR code receive panel (`Address` and `decred:` payment link tabs), send form with a `Max` spendable helper (hot wallets), recent account transactions with block explorer links, and invoice payment details.
- **Per-store accounts & admin isolation:** server administrators can create `dcrwallet` accounts (hot wallets) or import watch-only `dpub` accounts (hot or watch-only wallets), assign an account per store, generate receive addresses, inspect recent transactions, and send funds (hot wallets); non-admin store owners can enable/disable DCR payments and configure confirmation thresholds without accessing the shared wallet.
- **Rates & block explorer:** ships a built-in `decred` rate provider (Kraken `DCR/USD` + `BTC/USD` primary, with automatic fallback to CoinGecko, CoinPaprika, KuCoin, and Gate.io — KuCoin/Gate.io emergency fallbacks quote USDT as a USD proxy for `DCR_USD` while `DCR_BTC` cancels USDT out) covering `DCR_USD`, `DCR_BTC`, and non-USD currencies via `DCR_BTC * BTC_X`, and links transactions to `dcrdata.decred.org` (mainnet) or `testnet.dcrdata.org` (non-mainnet).

## Deployment

If you don't have BTCPay Server yet, follow the [official deployment guide](https://docs.btcpayserver.org/Docker/) to set it up with Docker.

If you already run BTCPay Server via [btcpayserver-docker](https://github.com/btcpayserver/btcpayserver-docker):

1. SSH into your BTCPay Server host as `root` (with `/etc/profile.d/btcpay-env.sh` loaded).

2. Create the wallet. This only needs to be done once. Choose **watch-only** (recommended — no private keys on the server, works with BIP-39 and hardware wallets) or **hot wallet**:

   - **Option A — Watch-only wallet (`dpub`, recommended):** export an account-level extended public key (`dpub` for mainnet, `tpub` for testnet — e.g. `m/44'/42'/0'` or a dedicated merchant account) from your BIP-39 wallet, hardware wallet, or Decrediton (`dcrctl --wallet getmasterpubkey <account>`), then run:

     ```bash
     cd "$BTCPAY_BASE_DIRECTORY/btcpayserver-docker"
     docker run -it --rm -v generated_dcr_wallet:/home/decred/.dcrwallet \
       "${BTCPAY_DCR_IMAGE:-ghcr.io/jzbz/decred:2.1.7}" dcrwallet --createwatchingonly
     ```

     Paste the `dpub...` key when prompted and answer **`n`** to adding an extra encryption layer for public data so `dcrwallet` starts unattended without a passphrase. Never paste a private key (`dprv`) or seed phrase here.

     > **Gap-limit note for external/hardware wallets:** BTCPay generates a fresh address per invoice with `gapPolicy="ignore"`. If a store accumulates more than 20 consecutive unpaid invoices, raise the gap limit on your external/hardware wallet (or run `accountsyncaddressindex` on Decrediton/`dcrwallet`) when sweeping funds so later paid addresses are discovered.

   - **Option B — Hot wallet (private keys on server):**

     ```bash
     cd "$BTCPAY_BASE_DIRECTORY/btcpayserver-docker"
     docker run -it --rm -v generated_dcr_wallet:/home/decred/.dcrwallet \
       "${BTCPAY_DCR_IMAGE:-ghcr.io/jzbz/decred:2.1.7}" dcrwallet --create
     ```

     Set a passphrase and **save the seed phrase** — this is the wallet backup. To restore an existing wallet, answer "yes" when asked if you have an existing seed (you can also enter an optional wallet birthday to speed up the initial rescan).

   > **Upgrading from an older root-based image:** the container now runs as unprivileged user `decred` (UID/GID `10001`) with its data directory at `/home/decred/.dcrwallet`. Before switching an existing `generated_dcr_wallet` volume from `/root/.dcrwallet`, update ownership once:
   > ```bash
   > docker run --rm --user 0 -v generated_dcr_wallet:/data debian:trixie-slim chown -R 10001:10001 /data
   > ```

   Each invoice reserves a fresh address past the wallet's gap limit, so when restoring from seed pass a raised gap limit (the compose fragment runs the wallet with `--gaplimit=200`) or funds received on later addresses will not be discovered.

3. Install this fork's custom Docker Compose fragment from a release tag (replacing `v1.2.2` with the latest tag from [GitHub Releases](https://github.com/jzbz/btcpayserver-decred-plugin/releases)) as `decred.custom.yml` (`*.custom.yml` is git-ignored by `btcpayserver-docker`, so `btcpay-update.sh` will not overwrite or conflict with it):

   ```bash
   cd "$BTCPAY_BASE_DIRECTORY/btcpayserver-docker"
   curl -fsSL https://raw.githubusercontent.com/jzbz/btcpayserver-decred-plugin/v1.2.2/docker-fragment/decred.yml \
     -o docker-compose-generator/docker-fragments/decred.custom.yml
   less docker-compose-generator/docker-fragments/decred.custom.yml
   ```

   Create two `0600` credential files alongside `$BTCPAY_BASE_DIRECTORY/.env`. Keeping them outside `.env` prevents `btcpay-setup.sh` and `btcpay-update.sh` from wiping them (both scripts rewrite `.env` from their own variable allowlist), and separating the wallet passphrase ensures the `btcpayserver` container never receives it:

   - **For watch-only wallets (Option A):** set RPC credentials and leave `.env.decred-wallet` empty (do **not** set `BTCPAY_DCR_WALLET_PASSPHRASE` — `dcrwallet` exits if `pass` is configured on a watch-only wallet):

     ```bash
     (
       umask 077
       cat <<'EOF' > "$BTCPAY_BASE_DIRECTORY/.env.decred-rpc"
     BTCPAY_DCR_RPC_USERNAME=btcpay
     BTCPAY_DCR_RPC_PASSWORD=change-me-to-a-strong-password
     EOF
       : > "$BTCPAY_BASE_DIRECTORY/.env.decred-wallet"
     )
     ```

   - **For hot wallets (Option B):** set both RPC credentials and the wallet passphrase from step 2:

     ```bash
     (
       umask 077
       cat <<'EOF' > "$BTCPAY_BASE_DIRECTORY/.env.decred-rpc"
     BTCPAY_DCR_RPC_USERNAME=btcpay
     BTCPAY_DCR_RPC_PASSWORD=change-me-to-a-strong-password
     EOF
       cat <<'EOF' > "$BTCPAY_BASE_DIRECTORY/.env.decred-wallet"
     BTCPAY_DCR_WALLET_PASSPHRASE=your-wallet-passphrase
     EOF
     )
     ```

   Because `env_file` values are not shell-expanded, `$` and backticks are safe; if a value contains spaces, `#`, quotes, or leading/trailing whitespace, wrap it in single quotes (`'...'`) per Docker Compose `env_file` syntax. The container entrypoint writes Go-quoted INI values under `[Application Options]` into a `0600` runtime config file so secrets never appear in process arguments.

4. Enable the custom fragment and apply the stack:

   ```bash
   btcpay-fragments add decred.custom
   ```

   > **Note:** Do **not** set `BTCPAYGEN_CRYPTO*=dcr` alongside `decred.custom` — stock `btcpayserver-docker`'s built-in `decred.yml` still points at an older image with hardcoded credentials and no `--gaplimit=200`. If you previously enabled upstream `dcr`, remove it from `BTCPAYGEN_CRYPTO*` or run `btcpay-fragments exclude decred` before adding `decred.custom`.
   >
   > On a brand-new server before the first `btcpay-setup.sh` run (before `btcpay-fragments` has a saved profile), select it via:
   > ```bash
   > export BTCPAYGEN_ADDITIONAL_FRAGMENTS="${BTCPAYGEN_ADDITIONAL_FRAGMENTS:+${BTCPAYGEN_ADDITIONAL_FRAGMENTS};}decred.custom"
   > . ./btcpay-setup.sh -i
   > ```

   This starts a `dcrwallet` container in SPV mode using `ghcr.io/jzbz/decred:2.1.7` alongside your existing stack and syncs headers and blocks from the Decred P2P network. To use a different image permanently, edit `image:` in `decred.custom.yml` (or export `BTCPAY_DCR_IMAGE` before running setup/update).

   To also pin TLS certificate validation between `btcpayserver` and `dcrwallet` using a dedicated cert-only volume (so `btcpayserver` never mounts `wallet.db` or `rpc.key`), install and enable the optional `opt-decred-tls-pin.custom.yml` fragment:

   ```bash
   curl -fsSL https://raw.githubusercontent.com/jzbz/btcpayserver-decred-plugin/v1.2.2/docker-fragment/opt-decred-tls-pin.yml \
     -o docker-compose-generator/docker-fragments/opt-decred-tls-pin.custom.yml
   less docker-compose-generator/docker-fragments/opt-decred-tls-pin.custom.yml
   btcpay-fragments add opt-decred-tls-pin.custom
   ```

   Without `BTCPAY_DCR_RPC_CERT`, the plugin logs a startup warning and accepts any TLS certificate on the private RPC link for backward compatibility.

5. Install the plugin from [GitHub Releases](https://github.com/jzbz/btcpayserver-decred-plugin/releases/latest) (or via Plugin Builder under **Server Settings > Plugins**, searching for `decred` / `Decred (DCR)`):

   - Download `BTCPayServer.Plugins.Decred.btcpay` (and verify `SHA256SUMS` with `SHA256SUMS.asc`).
   - In your BTCPay Server admin panel, open **Server Settings > Plugins**, use **Upload Plugin** to upload `BTCPayServer.Plugins.Decred.btcpay`, and restart BTCPay Server when prompted.

6. Open **Wallets > Decred** in your store's sidebar to check the sync status, enable DCR payments, and assign a `dcrwallet` account for the store. Server administrators can create seed-derived accounts (hot wallets) or use **Import Watch-Only Account (dpub)** to add separate per-store `dpub` accounts (works in both watch-only and hot wallets). Once `dcrwallet` is synced, the store is ready to accept DCR.

7. Create an invoice and select Decred as the payment method. Server administrators can use **Receive** on **Wallets > Decred** (and **Send** on hot wallets; watch-only wallets spend from your external or hardware wallet).

### Manual deployment

If you are not using `btcpayserver-docker`, you need:

- BTCPay Server >= 2.5.1 (the version the plugin is built against)
- A running `dcrwallet` instance (SPV mode recommended: `dcrwallet --spv`)

Set these environment variables on your BTCPay Server instance:

| Variable | Description | Example |
|---|---|---|
| `BTCPAY_DCR_WALLET_URI` | `dcrwallet` JSON-RPC endpoint (`https://` required when pinning a cert) | `https://dcrwallet:9110` |
| `BTCPAY_DCR_RPC_USERNAME` | RPC username | `btcpay` |
| `BTCPAY_DCR_RPC_PASSWORD` | RPC password (required; configured in `.env.decred-rpc` for Docker compose; no default) | `strong-rpc-password` |
| `BTCPAY_DCR_RPC_CERT` | Optional path to `dcrwallet`'s `rpc.cert`; pins TLS validation to that certificate (fails closed if missing, unreadable, or paired with a non-`https://` URI, and reloads automatically when created or rotated on disk) | `/etc/dcrwallet/rpc.cert` |

Then install the plugin DLL by placing it in BTCPay Server's `Plugins` directory and restarting.

## Using dcrctl

The Docker container includes `dcrctl` for direct wallet management. To keep RPC credentials off command lines and out of shell history, extract `rpcuser`/`rpcpass` once from the container's runtime config into a `0600` `dcrctl.conf` inside the persistent wallet volume (excluding the wallet unlock `pass` line):

```bash
docker exec btcpayserver_dcrwallet sh -c \
  'umask 077 && sed -n "s/^username=/rpcuser=/p; s/^password=/rpcpass=/p" /tmp/dcrwallet-runtime.conf > /home/decred/.dcrwallet/dcrctl.conf'

# Shorthand for running dcrctl against dcrwallet
dcrctl-wallet() {
  docker exec btcpayserver_dcrwallet dcrctl --wallet --configfile=/home/decred/.dcrwallet/dcrctl.conf "$@"
}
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

The Docker image (`Dockerfile.decred`, based on `debian:trixie-slim`, published at `ghcr.io/jzbz/decred:2.1.7`) packages `dcrwallet` and `dcrctl` from official Decred releases (`2.1.7`), verifying both the release manifest PGP signature (`decred-release-key.asc`) and SHA-256 checksums before extracting binaries.

- `docker-entrypoint.sh` writes Go-quoted runtime RPC credentials and wallet unlock settings under `[Application Options]` to a `0600` config file instead of passing secrets via command-line arguments.
- `docker-fragment/` contains the custom Compose fragments (`decred.yml`, `opt-decred-expose.yml`, `opt-decred-tls-pin.yml`) and reference `crypto-definitions-entry.json` for `btcpayserver-docker`.

## Development

### Prerequisites

- .NET 10 SDK

### Building and running unit tests

```bash
git clone --recursive https://github.com/jzbz/btcpayserver-decred-plugin.git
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
