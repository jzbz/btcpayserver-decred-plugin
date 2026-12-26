# BTCPay Server Decred Plugin - End-to-End Test

## Prerequisites

- .NET 10 SDK
- Go (to build `dcrd`/`dcrwallet`/`dcrctl`)
- PostgreSQL running
- `tmux`
- `jq`

## 1. Build Decred binaries

```bash
# Skip if you already have dcrd, dcrwallet, dcrctl in your PATH
git clone https://github.com/decred/dcrd && cd dcrd && go install . ./cmd/... && cd ..
git clone https://github.com/decred/dcrwallet && cd dcrwallet && go install . && cd ..
git clone https://github.com/decred/dcrctl && cd dcrctl && go install . && cd ..
```

## 2. Start the simnet harness

```bash
git clone https://github.com/decred/dcrdex
cd dcrdex/dex/testing/dcr
bash harness.sh
```

This opens a `tmux` session. Open a **new terminal** for the remaining steps.
The harness provides:

- `dcrd` RPC at `https://127.0.0.1:19561` (user: `user`, pass: `pass`)
- `trading1` wallet RPC at `https://127.0.0.1:19581` (user: `user`, pass: `pass`)
- TLS certs at `~/dextest/dcr/{alpha,trading1}/rpc.cert`

Verify it is running:

```bash
dcrctl --simnet -s 127.0.0.1:19561 -u user -P pass \
  -c ~/dextest/dcr/alpha/rpc.cert getblockcount
```

## 3. Clone, build, and run unit tests

```bash
git clone --recursive https://github.com/jzbz/btcpayserver-decred-plugin.git
cd btcpayserver-decred-plugin

# Build the solution and run offline unit tests first
dotnet build btcpay-decred-plugin.sln -c Release -p:AllowMissingPrunePackageData=true
dotnet run --no-build --project UnitTests/BTCPayServer.Plugins.Decred.UnitTests.csproj -c Release -p:AllowMissingPrunePackageData=true
```

All unit tests should pass before moving on to the live harness.

## 4. Run the RPC integration test (optional sanity check)

```bash
dotnet run --project Tests/HarnessTest.csproj -p:AllowMissingPrunePackageData=true
```

All tests should pass against the running `trading1` simnet wallet.

## 5. Set up PostgreSQL for BTCPay Server

```bash
# Create a database (skip if you already have one)
sudo -u postgres createdb btcpaytest
sudo -u postgres psql -c "CREATE USER btcpay WITH PASSWORD 'btcpay';"
sudo -u postgres psql -c "GRANT ALL ON DATABASE btcpaytest TO btcpay;"
sudo -u postgres psql -c "ALTER DATABASE btcpaytest OWNER TO btcpay;"
```

## 6. Install the plugin and run BTCPay Server

```bash
cd btcpayserver-decred-plugin

# Set Decred harness env vars (trading1 wallet)
export BTCPAY_DCR_WALLET_URI="https://127.0.0.1:19581"
export BTCPAY_DCR_RPC_USERNAME="user"
export BTCPAY_DCR_RPC_PASSWORD="pass"
# Optional: pin TLS certificate verification to trading1's rpc.cert
export BTCPAY_DCR_RPC_CERT="$HOME/dextest/dcr/trading1/rpc.cert"

# Set BTCPay Server config
export BTCPAY_POSTGRES="Host=localhost;Database=btcpaytest;Username=btcpay;Password=btcpay"
export BTCPAY_NETWORK="regtest"
export BTCPAY_DEBUGLOG="debug.log"

# Build the plugin DLL
dotnet build Plugins/Decred/BTCPayServer.Plugins.Decred.csproj -c Debug -p:AllowMissingPrunePackageData=true

# Copy plugin into the standard plugin directory
mkdir -p ~/.btcpayserver/Plugins/BTCPayServer.Plugins.Decred
cp Plugins/Decred/bin/Debug/net10.0/* ~/.btcpayserver/Plugins/BTCPayServer.Plugins.Decred/

# Run BTCPay Server (--no-launch-profile avoids launchSettings.json overriding env vars)
dotnet run --no-launch-profile --project submodules/btcpayserver/BTCPayServer/BTCPayServer.csproj
```

BTCPay Server starts at `http://localhost:23002` (regtest default port).

Look for these lines in the output to confirm the plugin loaded:
```text
Running plugin BTCPayServer.Plugins.Decred - <version>
Supported chains: BTC,DCR
DCR wallet availability changed to True
```

## 7. Configure BTCPay Server

1. Open `http://localhost:23002` in a browser.
2. Create an admin account and a store.
3. Under **Wallets** in the left sidebar, click **Decred**.
4. Confirm the header status dot is green and displays `Synced at block <height>`.
5. Toggle **Enable DCR payments** on and click **Save** in the sticky header.
6. Confirm a green status banner (`DCR payment method updated.`) appears.

## 8. Test a payment

### Create an invoice

1. In the store, go to **Invoices > Create Invoice**.
2. Set the currency to `DCR` and amount to `1`.
3. Create the invoice.
4. Open the checkout page — it should show a Decred payment address (starts with `Ss` on simnet) and QR code.

### Send DCR to it

In a terminal (not the `tmux` harness):

```bash
CERT=~/dextest/dcr/alpha/rpc.cert
ADDR="<paste the address from the invoice>"

# Send DCR from the alpha wallet
dcrctl --simnet -s 127.0.0.1:19562 -u user -P pass -c "$CERT" \
  --wallet sendtoaddress "$ADDR" 1.0

# Mine a block to confirm it
cd ~/dextest/dcr/harness-ctl && ./mine-alpha 1
```

### Verify

1. Wait up to 15 seconds (the plugin polls every 15s).
2. The invoice should detect the payment and, after mining a block, move to **Settled**.
3. Open the invoice details page and confirm the **Decred Payments** table displays the destination, truncated transaction ID, confirmation count, and paid amount.

## 9. Test wallet receive, accounts, recent transactions, and send

The plugin is connected to the `trading1` wallet. First, test generating a receive address and funding it from `alpha`:

1. Open **Wallets > Decred** in the sidebar.
2. Click **Receive** in the **Wallet** section — a QR code with **Address** / **Payment Link** (`decred:...`) tabs and a copy button should appear.
3. Fund that address from `alpha`:
   ```bash
   TRADING1_ADDR="<paste the generated receive address>"

   dcrctl --simnet -s 127.0.0.1:19562 -u user -P pass \
     -c ~/dextest/dcr/alpha/rpc.cert --wallet sendtoaddress "$TRADING1_ADDR" 10.0

   cd ~/dextest/dcr/harness-ctl && ./mine-alpha 1
   ```
4. Refresh **Wallets > Decred** and verify:
   - Spendable balance updates to reflect the incoming `10 DCR`.
   - The **Recent Transactions** table shows the incoming transaction with localized date, `receive` badge, confirmation count, and color-coded amount.
5. (Optional) Test **Create Wallet Account**: enter a new account name (e.g. `store-2`), click **Create Account**, and verify it appears in the **Account Name** dropdown.
6. Test sending funds:
   - Click **Send** (in the sticky header, Wallet section, or **Wallets > Decred > Send** sub-nav).
   - Get a destination address from `alpha`:
     ```bash
     dcrctl --simnet -s 127.0.0.1:19562 -u user -P pass \
       -c ~/dextest/dcr/alpha/rpc.cert --wallet getnewaddress
     ```
   - Enter the address and an amount (or test the **Max** button to populate the spendable balance), then click **Send Transaction**.
   - Confirm a success status banner with the transaction ID appears.

Note: the harness `trading1` wallet is already unlocked, so sending works without setting `BTCPAY_DCR_WALLET_PASSPHRASE`. In production Docker deployments, that env var must be set in `.env.decred-wallet` (see [README.md](../README.md)).

## Troubleshooting

**Plugin not loading:**
- Check the startup output for `Running plugin BTCPayServer.Plugins.Decred`.
- Make sure the DLL was copied to `~/.btcpayserver/Plugins/BTCPayServer.Plugins.Decred/`.
- If the plugin was disabled due to a crash, clear the state:
  ```bash
  rm -f ~/.btcpayserver/Plugins/commands
  ```

**Plugin fails to start with certificate error:**
- When `BTCPAY_DCR_RPC_CERT` is set, the file must exist and `BTCPAY_DCR_WALLET_URI` must use `https://` (the plugin fails closed otherwise).

**Wallet shows as unavailable:**
- Verify env vars are set correctly (`env | grep BTCPAY_DCR`).
- If `BTCPAY_DCR_RPC_CERT` is unset, the plugin accepts `dcrwallet`'s self-signed TLS certificate; if set, ensure it matches the running wallet's `rpc.cert`.
- Check that the harness is still running: `tmux has-session -t dcr-harness`.

**No Decred option in sidebar:**
- The plugin may not be loaded, or `BTCPAY_DCR_WALLET_URI` may be empty/unset — check startup logs.
- The sidebar link routes to `/stores/{storeId}/decredlike/DCR`.

**Invoice doesn't detect payment:**
- The listener polls every 15 seconds — wait a moment.
- Mine a block to trigger confirmation: `cd ~/dextest/dcr/harness-ctl && ./mine-alpha 1`.
- Check BTCPay Server logs for `Payment detected` messages.
- There is no manual check endpoint; the next poll cycle triggers the scan.

**Store settings don't save (404 on Save):**
- Rebuild and recopy the plugin after pulling new changes.
- Clear browser cache or try a private window.

**Fresh start (reset everything):**
```bash
# Stop BTCPay Server (Ctrl+C)
# Drop and recreate the database
sudo -u postgres dropdb btcpaytest && sudo -u postgres createdb -O btcpay btcpaytest
# Clear plugin state
rm -rf ~/.btcpayserver/Plugins/BTCPayServer.Plugins.Decred
rm -f ~/.btcpayserver/Plugins/commands
# Rebuild, recopy, and start again
dotnet build Plugins/Decred/BTCPayServer.Plugins.Decred.csproj -c Debug -p:AllowMissingPrunePackageData=true
mkdir -p ~/.btcpayserver/Plugins/BTCPayServer.Plugins.Decred
cp Plugins/Decred/bin/Debug/net10.0/* ~/.btcpayserver/Plugins/BTCPayServer.Plugins.Decred/
dotnet run --no-launch-profile --project submodules/btcpayserver/BTCPayServer/BTCPayServer.csproj
```
