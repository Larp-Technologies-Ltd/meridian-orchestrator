#!/usr/bin/env bash
# Install separately as the forced command of a restricted deploy key.
set -euo pipefail
umask 077
if [[ ! ${SSH_ORIGINAL_COMMAND:-} =~ ^deploy\ ([0-9a-f]{40})$ ]]; then
    echo 'Unsupported deployment command' >&2; exit 2
fi
tag=${BASH_REMATCH[1]}
root="$HOME/meridian-orchestrator"
test -f "$root/.env"
test -f "$root/compose.yaml"
exec 9>"$root/.deploy.lock"
flock -n 9 || { echo 'Another deployment is running' >&2; exit 1; }
work=$(mktemp -d "$root/.release.XXXXXXXX")
trap 'rm -rf -- "$work"' EXIT
cd "$root"
compose() { docker compose -p meridian-orchestrator --env-file "$root/.env" -f "$root/compose.yaml" "$@"; }
# Refuse first-time installations: rollback must always have a known image.
api=$(compose ps -q api)
test -n "$api" || { echo 'No running API to roll back to' >&2; exit 1; }
previous=$(docker inspect --format '{{.Image}}' "$api")
[[ $previous =~ ^sha256:[0-9a-f]{64}$ ]] || { echo 'Invalid previous image ID' >&2; exit 1; }
rollback_tag="rollback-${work##*.}"
docker image tag "$previous" "meridian-orchestrator:$rollback_tag"
# The stream is solely a docker-save archive from the trusted CI key.
docker load < /dev/stdin
docker image inspect "meridian-orchestrator:$tag" >/dev/null
ready() {
    for _ in $(seq 1 45); do
        if curl -fsS --max-time 3 http://127.0.0.1:18082/health/ready >/dev/null; then return 0; fi
        sleep 2
    done
    return 1
}
pin() {
    awk -v tag="$1" '
        /^[[:space:]]*(export[[:space:]]+)?MERIDIAN_TAG[[:space:]]*=/ { next }
        { print }
        END { print "MERIDIAN_TAG=" tag }
    ' "$root/.env" > "$work/pinned" && chmod 600 "$work/pinned" && mv "$work/pinned" "$root/.env"
}
rollback() {
    echo 'Release failed; restoring previous image' >&2
    if MERIDIAN_TAG="$rollback_tag" compose up -d --no-build --no-deps api && ready && pin "$rollback_tag"; then
        echo 'Previous image restored and ready' >&2
    else
        echo 'Rollback failed or previous image is not ready; operator action required' >&2
    fi
}
if ! MERIDIAN_TAG="$tag" compose up -d --no-build --no-deps api || ! ready; then
    rollback
    exit 1
fi
# Preserve every other line and use an atomic rename on the same filesystem.
if ! pin "$tag"; then
    rollback
    exit 1
fi
printf 'Deployment ready: %s\n' "$tag"
