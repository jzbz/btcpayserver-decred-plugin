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

escape_ini_string() {
    # go-flags parses quoted INI values with Go's strconv.Unquote. Escape
    # backslashes, quotes, tabs, CR, and LF so arbitrary credentials and
    # passphrases (including whitespace, quotes, and newlines) round-trip
    # verbatim without INI injection.
    printf '%s' "$1" | sed -z 's/\\/\\\\/g; s/"/\\"/g; s/\t/\\t/g; s/\r/\\r/g; s/\n/\\n/g'
}

if [ -n "${BTCPAY_DCR_RPC_USERNAME:-}" ] && [ -z "${BTCPAY_DCR_RPC_PASSWORD:-}" ]; then
    printf 'docker-entrypoint: BTCPAY_DCR_RPC_PASSWORD must be set when BTCPAY_DCR_RPC_USERNAME is set\n' >&2
    exit 1
fi
if [ -n "${BTCPAY_DCR_RPC_PASSWORD:-}" ] && [ -z "${BTCPAY_DCR_RPC_USERNAME:-}" ]; then
    printf 'docker-entrypoint: BTCPAY_DCR_RPC_USERNAME must be set when BTCPAY_DCR_RPC_PASSWORD is set\n' >&2
    exit 1
fi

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
    fi
    printf '\n[Application Options]\n' >> "$runtime_conf"
    if [ -n "${BTCPAY_DCR_RPC_USERNAME:-}" ]; then
        rpc_user="$(escape_ini_string "$BTCPAY_DCR_RPC_USERNAME")"
        printf 'username="%s"\n' "$rpc_user" >> "$runtime_conf"
    fi
    if [ -n "${BTCPAY_DCR_RPC_PASSWORD:-}" ]; then
        rpc_pass="$(escape_ini_string "$BTCPAY_DCR_RPC_PASSWORD")"
        printf 'password="%s"\n' "$rpc_pass" >> "$runtime_conf"
    fi
    if [ -n "${BTCPAY_DCR_WALLET_PASSPHRASE:-}" ]; then
        wallet_pass="$(escape_ini_string "$BTCPAY_DCR_WALLET_PASSPHRASE")"
        printf 'pass="%s"\n' "$wallet_pass" >> "$runtime_conf"
    fi
    umask "$old_umask"

    unset BTCPAY_DCR_WALLET_PASSPHRASE BTCPAY_DCR_RPC_USERNAME BTCPAY_DCR_RPC_PASSWORD \
          rpc_user rpc_pass wallet_pass
    shift
    exec dcrwallet --configfile="$runtime_conf" "$@"
fi

exec "$@"
