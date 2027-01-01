#!/bin/sh
set -eu

# Pass through commands other than dcrwallet (e.g. dcrctl, sh) unchanged.
if [ "${1:-}" != "dcrwallet" ]; then
    exec "$@"
fi

# Pass through interactive/utility modes or explicit --configfile unchanged.
for arg in "$@"; do
    case "$arg" in
        --create|--createwatchingonly|--createtemp|-V|--version|-h|--help|-C|--configfile|--configfile=*|-C*)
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

# When credentials, passphrase, or an explicit RPC cert path are supplied via
# environment variables, write them into a 0600 runtime config file so secrets
# never appear in CLI argv.
if [ -n "${BTCPAY_DCR_WALLET_PASSPHRASE:-}" ] || \
   [ -n "${BTCPAY_DCR_RPC_USERNAME:-}" ] || \
   [ -n "${BTCPAY_DCR_RPC_PASSWORD:-}" ] || \
   [ -n "${DCRWALLET_RPC_CERT:-}" ]; then
    wallet_home="${HOME:-/home/decred}/.dcrwallet"
    base_conf="${DCRWALLET_CONFIG_FILE:-${wallet_home}/dcrwallet.conf}"
    runtime_conf="${DCRWALLET_RUNTIME_CONF:-/tmp/dcrwallet-runtime.conf}"

    # If opt-in cert sharing points rpccert to a separate cert-only volume and
    # the wallet already has an rpc.cert in its data directory, atomically copy
    # only the public certificate (never rpc.key or wallet.db) without following
    # symlinks so concurrent readers never observe a truncated PEM file.
    if [ -n "${DCRWALLET_RPC_CERT:-}" ] && \
       [ ! -e "$DCRWALLET_RPC_CERT" ] && \
       [ ! -L "$DCRWALLET_RPC_CERT" ] && \
       [ -f "${wallet_home}/rpc.cert" ]; then
        cert_tmp="${DCRWALLET_RPC_CERT}.tmp.$$"
        rm -f -- "$cert_tmp"
        (set -C; cat "${wallet_home}/rpc.cert" > "$cert_tmp")
        chmod 0644 "$cert_tmp"
        mv -f -- "$cert_tmp" "$DCRWALLET_RPC_CERT"
    fi

    old_umask="$(umask)"
    umask 077
    rm -f -- "$runtime_conf"
    (set -C; : > "$runtime_conf")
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
    if [ -n "${DCRWALLET_RPC_CERT:-}" ]; then
        rpc_cert="$(escape_ini_string "$DCRWALLET_RPC_CERT")"
        printf 'rpccert="%s"\n' "$rpc_cert" >> "$runtime_conf"
    fi
    umask "$old_umask"

    unset BTCPAY_DCR_WALLET_PASSPHRASE BTCPAY_DCR_RPC_USERNAME BTCPAY_DCR_RPC_PASSWORD \
          DCRWALLET_RPC_CERT rpc_user rpc_pass wallet_pass rpc_cert
    shift
    exec dcrwallet --configfile="$runtime_conf" "$@"
fi

exec "$@"
