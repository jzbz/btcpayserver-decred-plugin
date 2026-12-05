#!/bin/sh
set -eu

# Pass through commands other than dcrwallet (e.g. dcrctl, sh) unchanged.
if [ "${1:-}" != "dcrwallet" ]; then
    exec "$@"
fi

# Pass through interactive/utility modes or explicit --configfile unchanged.
for arg in "$@"; do
    case "$arg" in
        --create|--createtemp|-V|--version|-h|--help|-C|--configfile|--configfile=*|-C*)
            exec "$@"
            ;;
    esac
done

nl='
'
for var in BTCPAY_DCR_RPC_USERNAME BTCPAY_DCR_RPC_PASSWORD BTCPAY_DCR_WALLET_PASSPHRASE; do
    eval "val=\${$var:-}"
    case "$val" in
        *"$nl"*)
            printf 'docker-entrypoint: %s must not contain newlines\n' "$var" >&2
            exit 1
            ;;
    esac
done

# When credentials or passphrase are supplied via environment variables, write
# them into a 0600 runtime config file so they never appear in CLI argv.
if [ -n "${BTCPAY_DCR_WALLET_PASSPHRASE:-}" ] || \
   [ -n "${BTCPAY_DCR_RPC_USERNAME:-}" ] || \
   [ -n "${BTCPAY_DCR_RPC_PASSWORD:-}" ]; then
    base_conf="${DCRWALLET_CONFIG_FILE:-/root/.dcrwallet/dcrwallet.conf}"
    runtime_conf="${DCRWALLET_RUNTIME_CONF:-/tmp/dcrwallet-runtime.conf}"

    old_umask="$(umask)"
    umask 077
    : > "$runtime_conf"
    if [ -f "$base_conf" ]; then
        cat "$base_conf" > "$runtime_conf"
        printf '\n' >> "$runtime_conf"
    fi
    if [ -n "${BTCPAY_DCR_RPC_USERNAME:-}" ]; then
        printf 'username=%s\n' "$BTCPAY_DCR_RPC_USERNAME" >> "$runtime_conf"
    fi
    if [ -n "${BTCPAY_DCR_RPC_PASSWORD:-}" ]; then
        printf 'password=%s\n' "$BTCPAY_DCR_RPC_PASSWORD" >> "$runtime_conf"
    fi
    if [ -n "${BTCPAY_DCR_WALLET_PASSPHRASE:-}" ]; then
        printf 'pass=%s\n' "$BTCPAY_DCR_WALLET_PASSPHRASE" >> "$runtime_conf"
    fi
    umask "$old_umask"

    unset BTCPAY_DCR_WALLET_PASSPHRASE BTCPAY_DCR_RPC_USERNAME BTCPAY_DCR_RPC_PASSWORD
    shift
    exec dcrwallet --configfile="$runtime_conf" "$@"
fi

exec "$@"
