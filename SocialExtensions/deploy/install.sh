#!/usr/bin/env bash
# Social Extensions server installer for Debian 12/13 (e.g. a Proxmox LXC). Run as root from the extracted bundle:
#
#   tar xzf socialext-server-x64.tar.gz
#   ./socialext-server/install.sh                 install, or upgrade keeping config + data
#   ./socialext-server/install.sh --reconfigure   upgrade and ask for the settings again
#   ./socialext-server/install.sh --check-cvr <id> test the CVR service account against one profile
#   ./socialext-server/install.sh --uninstall     remove service + program (keeps config and data)
#
# Layout:  /opt/socialext           program (replaced on upgrade)
#          /etc/socialext/socialext.env  settings + secrets (root:socialext, 0640)
#          /var/lib/socialext       database + images  <- back this up
# Service: systemctl status socialext   /   journalctl -u socialext -f
#
# Every prompt can be pre-answered with an environment variable for unattended installs:
#   SX_PUBLIC_URL SX_LISTEN SX_TRUSTED_PROXIES SX_TRUST_CLOUDFLARE SX_CVR_USERNAME SX_CVR_ACCESS_KEY
#   SX_ADMIN_PASSWORD SX_DISCORD_WEBHOOK SX_CHECK_USER_ID  (SX_NONINTERACTIVE=1 never prompts)
set -euo pipefail

DEFAULT_PUBLIC_URL="https://socialext.kneesox.moe"
DEFAULT_LISTEN="0.0.0.0:8080"
SERVICE=socialext
SVC_USER=socialext
APP_DIR=/opt/socialext
CONF_DIR=/etc/socialext
ENV_FILE=$CONF_DIR/socialext.env
DATA_DIR=/var/lib/socialext
UNIT=/etc/systemd/system/$SERVICE.service

here="$(cd "$(dirname "$0")" && pwd)"
bold() { printf '\033[1m%s\033[0m\n' "$*"; }
info() { printf '  %s\n' "$*"; }
warn() { printf '\033[33mWARNING:\033[0m %s\n' "$*" >&2; }
die()  { printf '\033[31mERROR:\033[0m %s\n' "$*" >&2; exit 1; }

# ---------------------------------------------------------------- prompts

interactive() { [[ "${SX_NONINTERACTIVE:-0}" != 1 && -t 0 ]]; }

# ask VAR "Question" default   (uses $VAR from the environment if already set)
ask() {
    local var=$1 q=$2 def=${3-} ans
    if [[ -n "${!var-}" ]]; then return; fi
    if ! interactive; then printf -v "$var" '%s' "$def"; return; fi
    read -r -p "  $q${def:+ [$def]}: " ans
    printf -v "$var" '%s' "${ans:-$def}"
}

# ask_secret VAR "Question"   (hidden input, asked twice)
ask_secret() {
    local var=$1 q=$2 a b
    if [[ -n "${!var-}" ]]; then return; fi
    interactive || { printf -v "$var" '%s' ""; return; }
    while true; do
        read -r -s -p "  $q: " a; echo
        if [[ -z "$a" ]]; then printf -v "$var" '%s' ""; return; fi
        read -r -s -p "  Again to confirm: " b; echo
        if [[ "$a" == "$b" ]]; then printf -v "$var" '%s' "$a"; return; fi
        echo "  They didn't match, try again."
    done
}

# Values go into a systemd EnvironmentFile that is also sourced by bash, so keep them to a safe character set.
safe_value() { [[ "$1" =~ ^[A-Za-z0-9._~:/@%+=,-]*$ ]]; }

# ---------------------------------------------------------------- steps

check_system() {
    [[ $EUID -eq 0 ]] || die "Run this as root."
    [[ -f /etc/debian_version ]] || die "This installer is for Debian."
    command -v systemctl >/dev/null || die "systemd is required."
    [[ -x "$here/app/SocialExtensions.Server" ]] || die "Run install.sh from the extracted bundle (app/ is missing next to it)."
    local arch rid; arch=$(uname -m); rid=$(cat "$here/app/.rid" 2>/dev/null || echo linux-x64)
    case "$arch:$rid" in
        x86_64:linux-x64|aarch64:linux-arm64) ;;
        *) die "This bundle is $rid but this machine is $arch. Build the matching one: deploy/build-release.sh linux-${arch/x86_64/x64}" ;;
    esac
}

install_packages() {
    bold "Installing system libraries"
    export DEBIAN_FRONTEND=noninteractive
    apt-get update -qq
    local icu ssl
    icu=$(apt-cache --names-only search '^libicu[0-9]+$' | awk '{print $1}' | sort -V | tail -1)
    [[ -n "$icu" ]] || die "No libicu package found."
    if apt-cache show libssl3t64 >/dev/null 2>&1; then ssl=libssl3t64; else ssl=libssl3; fi
    apt-get install -y -qq --no-install-recommends ca-certificates curl tzdata zlib1g libstdc++6 libgcc-s1 "$icu" "$ssl" >/dev/null
    info "ok ($icu, $ssl)"
}

create_user_and_dirs() {
    if ! id "$SVC_USER" >/dev/null 2>&1; then
        useradd --system --home-dir "$DATA_DIR" --no-create-home --shell /usr/sbin/nologin "$SVC_USER"
    fi
    install -d -m 0750 -o "$SVC_USER" -g "$SVC_USER" "$DATA_DIR"
    install -d -m 0750 -o root -g "$SVC_USER" "$CONF_DIR"
}

configure() {
    if [[ -f "$ENV_FILE" && "${RECONFIGURE:-0}" != 1 ]]; then
        info "Keeping existing settings in $ENV_FILE (use --reconfigure to change them)."
        return
    fi
    # Re-use current values as defaults when reconfiguring.
    local cur_url="" cur_listen="" cur_proxies="" cur_cf="" cur_user=""
    if [[ -f "$ENV_FILE" ]]; then
        cur_url=$(sed -n 's/^SX__PublicBaseUrl=//p' "$ENV_FILE")
        cur_listen=$(sed -n 's#^ASPNETCORE_URLS=http://##p' "$ENV_FILE")
        cur_proxies=$(sed -n 's/^SX__TrustedProxies=//p' "$ENV_FILE")
        cur_cf=$(sed -n 's/^SX__TrustCloudflareHeaders=//p' "$ENV_FILE")
        cur_user=$(sed -n 's/^SX__CvrServiceUsername=//p' "$ENV_FILE")
    fi

    bold "Settings"
    ask SX_PUBLIC_URL "Public URL (what players put in the mod's ServerUrl)" "${cur_url:-$DEFAULT_PUBLIC_URL}"
    SX_PUBLIC_URL=${SX_PUBLIC_URL%/}
    [[ "$SX_PUBLIC_URL" =~ ^https://[A-Za-z0-9.-]+(:[0-9]+)?$ ]] || die "Public URL must look like https://host (no path)."

    ask SX_LISTEN "Listen address:port (your reverse proxy connects here)" "${cur_listen:-$DEFAULT_LISTEN}"
    [[ "$SX_LISTEN" =~ ^(\[[0-9A-Fa-f:]+\]|[0-9.]+|\*|\+|localhost):[0-9]{1,5}$ ]] || die "Listen must look like 0.0.0.0:8080 or 127.0.0.1:8080."

    echo "  Reverse proxy address(es): the IP(s) your proxy connects to this container from, so players'"
    echo "  real IPs are used for rate limiting. Comma-separated IPs or CIDR ranges, e.g. 10.0.0.2 or 10.0.0.0/24."
    echo "  Leave empty only if the proxy runs inside this container."
    ask SX_TRUSTED_PROXIES "Trusted proxy address(es)" "${cur_proxies}"
    safe_value "$SX_TRUSTED_PROXIES" || die "Trusted proxies contain unexpected characters."

    echo "  Only answer yes if traffic reaches your proxy exclusively through Cloudflare (orange cloud) and the"
    echo "  origin can't be reached any other way; otherwise anyone could fake their IP for rate limiting."
    ask SX_TRUST_CLOUDFLARE "Behind Cloudflare? (yes/no)" "${cur_cf:-no}"
    case "${SX_TRUST_CLOUDFLARE,,}" in y|yes|true) SX_TRUST_CLOUDFLARE=true ;; *) SX_TRUST_CLOUDFLARE=false ;; esac

    echo "  CVR service account: a SEPARATE account (not your main one). The server only uses it to read"
    echo "  public profiles when someone verifies. Its AccessKey is in that account's CVR config."
    ask SX_CVR_USERNAME "CVR service account username" "$cur_user"
    [[ -n "$SX_CVR_USERNAME" ]] || die "The CVR service account username is required."
    safe_value "$SX_CVR_USERNAME" || die "Username contains unexpected characters."
    local keep_key=""
    if [[ -z "${SX_CVR_ACCESS_KEY-}" && -f "$ENV_FILE" ]]; then
        keep_key=$(sed -n 's/^SX__CvrServiceAccessKey=//p' "$ENV_FILE")
        if [[ -n "$keep_key" ]]; then echo "  (Leave the AccessKey empty to keep the current one.)"; fi
    fi
    ask_secret SX_CVR_ACCESS_KEY "CVR service account AccessKey (hidden)"
    if [[ -z "$SX_CVR_ACCESS_KEY" ]]; then SX_CVR_ACCESS_KEY=$keep_key; fi
    [[ -n "$SX_CVR_ACCESS_KEY" ]] || die "The CVR service account AccessKey is required."
    safe_value "$SX_CVR_ACCESS_KEY" || die "AccessKey contains unexpected characters."

    local keep_admin="" generated=0
    if [[ -z "${SX_ADMIN_PASSWORD-}" && -f "$ENV_FILE" ]]; then
        keep_admin=$(sed -n 's/^SX__AdminPassword=//p' "$ENV_FILE")
        if [[ -n "$keep_admin" ]]; then echo "  (Leave the admin password empty to keep the current one.)"; fi
    else
        echo "  Admin panel password (12+ characters). Leave empty to generate one."
    fi
    ask_secret SX_ADMIN_PASSWORD "Admin panel password (hidden)"
    if [[ -z "$SX_ADMIN_PASSWORD" ]]; then
        if [[ -n "$keep_admin" ]]; then SX_ADMIN_PASSWORD=$keep_admin
        else SX_ADMIN_PASSWORD=$(head -c 24 /dev/urandom | base64 | tr '+/' '-_' | tr -d '=\n'); generated=1; fi
    fi
    (( ${#SX_ADMIN_PASSWORD} >= 12 )) || die "The admin password must be at least 12 characters."
    safe_value "$SX_ADMIN_PASSWORD" || die "Admin password: use letters, digits and . _ ~ : / @ % + = , - only."

    local cur_hook=""
    if [[ -f "$ENV_FILE" ]]; then cur_hook=$(sed -n 's/^SX__DiscordWebhookUrl=//p' "$ENV_FILE"); fi
    if [[ -z "${SX_DISCORD_WEBHOOK+x}" ]]; then
        echo "  Discord webhook for the mod team (new reports, auto-hidden banners, bans...). Optional."
        echo "  Discord: channel settings > Integrations > Webhooks > New Webhook > Copy Webhook URL."
        if [[ -n "$cur_hook" ]]; then echo "  (Leave empty to keep the current one, or type 'none' to turn it off.)"; fi
    fi
    ask SX_DISCORD_WEBHOOK "Discord webhook URL (empty = none)" ""
    if [[ -z "$SX_DISCORD_WEBHOOK" ]]; then SX_DISCORD_WEBHOOK=$cur_hook; fi
    if [[ "${SX_DISCORD_WEBHOOK,,}" == none ]]; then SX_DISCORD_WEBHOOK=""; fi
    if [[ -n "$SX_DISCORD_WEBHOOK" && ! "$SX_DISCORD_WEBHOOK" =~ ^https://(discord\.com|discordapp\.com|ptb\.discord\.com|canary\.discord\.com)/api/webhooks/[0-9]{5,30}/[A-Za-z0-9_-]{20,200}$ ]]; then
        die "That isn't a Discord webhook URL (https://discord.com/api/webhooks/<id>/<token>)."
    fi

    local tmp; tmp=$(mktemp "$CONF_DIR/.env.XXXXXX")
    cat > "$tmp" <<ENV
# Social Extensions server settings. Written by install.sh; edit and run: systemctl restart $SERVICE
ASPNETCORE_URLS=http://$SX_LISTEN
SX__PublicBaseUrl=$SX_PUBLIC_URL
SX__DataDir=$DATA_DIR
SX__TrustedProxies=$SX_TRUSTED_PROXIES
SX__TrustCloudflareHeaders=$SX_TRUST_CLOUDFLARE
SX__CvrServiceUsername=$SX_CVR_USERNAME
SX__CvrServiceAccessKey=$SX_CVR_ACCESS_KEY
SX__AdminPassword=$SX_ADMIN_PASSWORD
SX__DiscordWebhookUrl=$SX_DISCORD_WEBHOOK
ENV
    chown root:"$SVC_USER" "$tmp"; chmod 0640 "$tmp"; mv -f "$tmp" "$ENV_FILE"
    info "Saved to $ENV_FILE"
    if [[ $generated == 1 ]]; then
        echo
        bold "Generated admin panel password (shown once; it's also in $ENV_FILE):"
        echo "  $SX_ADMIN_PASSWORD"
        echo
    fi
}

install_app() {
    bold "Installing program to $APP_DIR"
    systemctl stop "$SERVICE" 2>/dev/null || true
    rm -rf "$APP_DIR.new"
    cp -a "$here/app" "$APP_DIR.new"
    chown -R root:root "$APP_DIR.new"
    chmod -R u=rwX,go=rX "$APP_DIR.new"
    chmod 755 "$APP_DIR.new/SocialExtensions.Server"
    rm -rf "$APP_DIR.old"
    if [[ -d "$APP_DIR" ]]; then mv "$APP_DIR" "$APP_DIR.old"; fi
    mv "$APP_DIR.new" "$APP_DIR"
    if [[ -d "$APP_DIR.old" ]]; then info "Previous version kept in $APP_DIR.old"; fi
    # Catch missing system libraries now rather than at the first upload.
    local missing
    missing=$(find "$APP_DIR" -name '*.so' -exec ldd {} \; 2>/dev/null | grep 'not found' | sort -u || true)
    [[ -z "$missing" ]] || die "Missing system libraries:"$'\n'"$missing"
}

write_unit() {
    cat > "$UNIT" <<UNIT
[Unit]
Description=Social Extensions server
After=network-online.target
Wants=network-online.target

[Service]
Type=exec
User=$SVC_USER
Group=$SVC_USER
WorkingDirectory=$APP_DIR
EnvironmentFile=$ENV_FILE
Environment=ASPNETCORE_ENVIRONMENT=Production DOTNET_CLI_TELEMETRY_OPTOUT=1 HOME=$DATA_DIR
ExecStart=$APP_DIR/SocialExtensions.Server
Restart=on-failure
RestartSec=5
UMask=0077

# Hardening
NoNewPrivileges=yes
ProtectSystem=strict
ReadWritePaths=$DATA_DIR
ProtectHome=yes
PrivateTmp=yes
PrivateDevices=yes
ProtectKernelTunables=yes
ProtectKernelModules=yes
ProtectControlGroups=yes
RestrictSUIDSGID=yes
LockPersonality=yes
RestrictRealtime=yes
CapabilityBoundingSet=
AmbientCapabilities=

[Install]
WantedBy=multi-user.target
UNIT
    # Start every install with the full sandbox; start_service re-adds the fallback only if it's still needed.
    rm -f "$UNIT.d/no-namespace.conf"
    rmdir "$UNIT.d" 2>/dev/null || true
    systemctl daemon-reload
}

SANDBOX_LEVEL=0
setup_failed() {
    local st
    systemctl is-active --quiet "$SERVICE" && return 1
    st=$(systemctl show "$SERVICE" -p ExecMainStatus --value 2>/dev/null || echo 0)
    [[ "$st" =~ ^[0-9]+$ ]] && (( st >= 200 && st <= 245 ))
}

# Level 1: drop seccomp/device/kernel options, keep the filesystem sandbox. Level 2: drop the filesystem sandbox too.
sandbox_fallback() {
    SANDBOX_LEVEL=$1
    mkdir -p "$UNIT.d"
    {
        echo "# Written by install.sh: this container can't apply these sandbox options."
        echo "[Service]"
        echo "RestrictSUIDSGID=no"
        echo "LockPersonality=no"
        echo "RestrictRealtime=no"
        echo "PrivateDevices=no"
        echo "ProtectKernelTunables=no"
        echo "ProtectKernelModules=no"
        echo "ProtectControlGroups=no"
        if (( $1 >= 2 )); then
            echo "ProtectSystem=no"
            echo "ReadWritePaths="
            echo "ProtectHome=no"
            echo "PrivateTmp=no"
        fi
    } > "$UNIT.d/no-namespace.conf"
    systemctl daemon-reload
    systemctl reset-failed "$SERVICE" 2>/dev/null || true
    systemctl restart "$SERVICE" || true
    sleep 2
}

start_service() {
    bold "Starting service"
    systemctl enable "$SERVICE" >/dev/null 2>&1
    systemctl restart "$SERVICE" || true
    sleep 2
    # Exit codes 200-245 = systemd couldn't set the process up (e.g. 226/NAMESPACE, 217/USER). That happens in
    # unprivileged LXCs that can't apply some sandbox features. Step down the sandbox until it starts.
    if setup_failed; then
        warn "This container can't apply all of systemd's sandboxing (enabling 'nesting' on the LXC usually fixes it)."
        sandbox_fallback 1
        if setup_failed; then sandbox_fallback 2; fi
        if systemctl is-active --quiet "$SERVICE"; then
            warn "Running with a reduced sandbox (level $SANDBOX_LEVEL, see $UNIT.d/no-namespace.conf). It still runs as the unprivileged '$SVC_USER' user."
        fi
    fi
    systemctl is-active --quiet "$SERVICE" || {
        journalctl -u "$SERVICE" -n 30 --no-pager >&2 || true
        die "The service didn't start. The log above says why."
    }

    local hostport port host
    hostport=$(sed -n 's#^ASPNETCORE_URLS=http://##p' "$ENV_FILE"); port=${hostport##*:}; host=${hostport%:*}
    case "$host" in 0.0.0.0|\*|+|localhost) host=127.0.0.1 ;; "[::]") host="[::1]" ;; esac
    for _ in $(seq 1 20); do
        curl -fsS "http://$host:$port/health" >/dev/null 2>&1 && { info "Running, health check OK on http://$hostport"; return; }
        sleep 1
    done
    journalctl -u "$SERVICE" -n 30 --no-pager >&2 || true
    die "The service is running but /health doesn't answer on http://$host:$port."
}

check_cvr() {
    local id=$1
    bold "Checking the CVR service account"
    [[ "$id" =~ ^[0-9A-Fa-f-]{36}$ ]] || { warn "'$id' isn't a CVR user id (a GUID)."; return 1; }
    # Same settings and user as the service; one API call.
    local out rc=0
    out=$(runuser -u "$SVC_USER" -- env -i PATH=/usr/bin:/bin HOME="$DATA_DIR" ASPNETCORE_ENVIRONMENT=Production \
        bash -c "cd '$APP_DIR' && set -a && . '$ENV_FILE' && set +a && exec ./SocialExtensions.Server --check-cvr '$id'" 2>&1) || rc=$?
    if [[ $rc -ne 0 && ! "$out" =~ (OK:|FAILED:) ]]; then printf '%s\n' "$out" | tail -15 | sed 's/^/  /'; fi
    grep -E 'OK:|FAILED:|CVR API|Invalid configuration|SX:' <<<"$out" | sed 's/^ */  /' || true
    return $rc
}

maybe_check_cvr() {
    local id="${SX_CHECK_USER_ID-}"
    if [[ -z "$id" ]] && interactive; then
        echo "  To confirm the service account works, enter any CVR user id (a GUID, e.g. your own)."
        read -r -p "  CVR user id to test with (empty to skip): " id
    fi
    [[ -n "$id" ]] || { warn "Skipped the CVR check. Run later: $0 --check-cvr <user id>"; return 0; }
    if check_cvr "$id"; then return 0; fi
    warn "The service account couldn't read that profile, so players can't verify yet."
    warn "Check the username/AccessKey ($0 --reconfigure), then: $0 --check-cvr <user id>"
}

summary() {
    local url hostport
    url=$(sed -n 's/^SX__PublicBaseUrl=//p' "$ENV_FILE"); hostport=$(sed -n 's#^ASPNETCORE_URLS=http://##p' "$ENV_FILE")
    echo
    bold "Done."
    cat <<TXT
  Reverse proxy:  $url  ->  http://<this container's IP>:${hostport##*:}
                  - pass X-Forwarded-For and X-Forwarded-Proto
                  - allow request bodies of at least 10 MB (banner uploads are up to 8 MB)
                  - consider restricting /admin to your own IPs
  Mod setting:    ServerUrl = "$url"   (must match exactly)
  Admin panel:    $url/admin
  Data/backups:   $DATA_DIR   (sx.db + images/; stop the service or use sqlite3 .backup for a consistent copy)
  Logs:           journalctl -u $SERVICE -f
TXT
}

uninstall() {
    [[ $EUID -eq 0 ]] || die "Run this as root."
    systemctl disable --now "$SERVICE" 2>/dev/null || true
    rm -rf "$UNIT" "$UNIT.d" "$APP_DIR" "$APP_DIR.old" "$APP_DIR.new"
    systemctl daemon-reload
    bold "Removed the service and program."
    info "Kept settings ($CONF_DIR), data ($DATA_DIR) and the '$SVC_USER' user. Delete them yourself if you want them gone."
}

# ---------------------------------------------------------------- main

case "${1-}" in
    --uninstall) uninstall; exit 0 ;;
    --check-cvr)
        [[ $EUID -eq 0 ]] || die "Run this as root."
        [[ -n "${2-}" ]] || die "Usage: $0 --check-cvr <CVR user id>"
        [[ -f "$ENV_FILE" && -x "$APP_DIR/SocialExtensions.Server" ]] || die "Not installed yet."
        check_cvr "$2" || exit 1
        exit 0 ;;
    --reconfigure) RECONFIGURE=1 ;;
    "") ;;
    *) die "Unknown option '$1'. Options: --reconfigure, --check-cvr <id>, --uninstall" ;;
esac

check_system
install_packages
create_user_and_dirs
configure
install_app
write_unit
start_service
maybe_check_cvr
summary
