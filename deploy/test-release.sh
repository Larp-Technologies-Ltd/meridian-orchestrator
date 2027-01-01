#!/usr/bin/env bash
set -euo pipefail
dir=$(cd "$(dirname "$0")" && pwd)
tmp=$(mktemp -d "${TMPDIR:-/tmp}/meridian-test.XXXXXXXX")
trap 'rm -rf -- "$tmp"' EXIT
export HOME="$tmp" PATH="$tmp/bin:$PATH"
mkdir -p "$tmp/bin" "$HOME/meridian-orchestrator"
root="$HOME/meridian-orchestrator"
sha=1111111111111111111111111111111111111111
export SSH_ORIGINAL_COMMAND="deploy $sha" scenario
cat > "$tmp/bin/docker" <<'MOCK'
#!/usr/bin/env bash
set -eu
printf '%s | %s\n' "${MERIDIAN_TAG:-}" "$*" >> "$HOME/calls"
case "$*" in
    *' ps -q api') [[ $scenario == missing ]] || echo api ;;
    "inspect --format {{.Image}} api") printf 'sha256:'; printf 'a%.0s' {1..64}; echo ;;
    'image tag '*) ;;
    load) cat >/dev/null ;;
    'image inspect '*) [[ $scenario != imagefail ]] ;;
    *' up -d --no-build --no-deps api')
        if [[ $scenario == upfail && ${MERIDIAN_TAG:-} != rollback-* ]]; then exit 1; fi ;;
    *) echo "Unexpected docker call: $*" >&2; exit 99 ;;
esac
MOCK
cat > "$tmp/bin/curl" <<'MOCK'
#!/usr/bin/env bash
if [[ $scenario == unhealthy ]]; then
    count=$(cat "$HOME/count" 2>/dev/null || echo 0)
    count=$((count + 1)); echo "$count" > "$HOME/count"
    [[ $count -gt 45 ]]
fi
MOCK
printf '#!/bin/sh\nexit 0\n' > "$tmp/bin/sleep"
chmod +x "$tmp/bin/"*
for scenario in success unhealthy upfail missing imagefail invalid; do
    printf 'KEY=synthetic-secret\nMERIDIAN_TAG=old\n' > "$root/.env"
    printf 'server-owned compose\n' > "$root/compose.yaml"
    : > "$HOME/calls"
    rm -f "$HOME/count"
    export SSH_ORIGINAL_COMMAND="deploy $sha"
    [[ $scenario != invalid ]] || export SSH_ORIGINAL_COMMAND='deploy invalid; id'
    result=0
    bash "$dir/receive-release.sh" <<< synthetic-image > "$HOME/output" 2>&1 || result=$?
    grep -qx KEY=synthetic-secret "$root/.env"
    grep -qx 'server-owned compose' "$root/compose.yaml"
    ! grep -q synthetic-secret "$HOME/output"
    case "$scenario" in
        success) [[ $result == 0 ]]; grep -qx "MERIDIAN_TAG=$sha" "$root/.env" ;;
        unhealthy|upfail) [[ $result != 0 ]]; grep -Eq '^MERIDIAN_TAG=rollback-[A-Za-z0-9]+$' "$root/.env"; grep -q '^rollback-.* up -d --no-build --no-deps api$' "$HOME/calls" ;;
        *) [[ $result != 0 ]]; grep -qx MERIDIAN_TAG=old "$root/.env"; ! grep -q ' up -d ' "$HOME/calls" ;;
    esac
    echo "PASS $scenario"
done
export SSH_ORIGINAL_COMMAND="deploy $sha"
printf 'KEY=synthetic-secret\nMERIDIAN_TAG=old\n' > "$root/.env"
: > "$HOME/calls"
(
    flock -n 8
    if bash "$dir/receive-release.sh" <<< synthetic-image > "$HOME/output" 2>&1; then exit 1; fi
) 8>"$root/.deploy.lock"
grep -q 'Another deployment is running' "$HOME/output"
test ! -s "$HOME/calls"
grep -qx MERIDIAN_TAG=old "$root/.env"
echo 'PASS lock'
