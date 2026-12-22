#!/bin/bash
# Installs a new version of the store. The GitHub workflow pipes a gzipped image into this over SSH.
# It lives on the server as /usr/local/sbin/store-deploy, owned by root. Copy it there by hand after changing it:
# the workflow can't, so a stolen deploy key can only replace the store, not run commands.
#
# Usage: store-deploy <commit> < image.tar.gz
set -Eeuo pipefail # -E: a failure inside a function has to reach the rollback too
umask 077

DIR=${STORE_DIR:-/opt/iw4madmin-store-net}
CONTAINER=${STORE_CONTAINER:-iw4madmin-store-net}
VOLUME=${STORE_VOLUME:-iw4madmin_store_data}
BACKUPS=${STORE_BACKUPS:-/root/store-backups}
IMAGE=iw4madmin-store
KEEP=5

tag=${1:-}
[[ $tag =~ ^[0-9a-f]{7}$ ]] || { echo "Expected a 7 character commit, nothing else."; exit 2; }

exec 9> "/run/lock/$CONTAINER-deploy.lock"
flock -w 300 9 || { echo "Another deploy is still running."; exit 1; }

# log here too, so that losing the connection can't fail a deploy halfway: tee -p goes on without its reader
exec > >(trap '' HUP INT TERM; exec tee -p -a "${STORE_LOG:-/var/log/store-deploy.log}") 2>&1
echo "$(date '+%F %T') deploying $tag"

tmp=$(mktemp -d /var/tmp/store-deploy.XXXXXX)
trap 'rm -rf "$tmp"' EXIT
head -c 1G > "$tmp/image.tar.gz"
gunzip "$tmp/image.tar.gz"

# an archive can carry any names, and this one mustn't replace another image on this server
python3 -I - "$tmp/image.tar" "$IMAGE:$tag" <<'PY'
import json, sys, tarfile
path, expected = sys.argv[1:]
names = set()
with tarfile.open(path) as tar:
    files = {m.name.removeprefix("./"): m for m in tar.getmembers() if m.isfile()}
    for image in json.load(tar.extractfile(files["manifest.json"])):
        names.update(image.get("RepoTags") or [])
    if "index.json" in files:
        for entry in json.load(tar.extractfile(files["index.json"]))["manifests"]:
            name = entry.get("annotations", {}).get("io.containerd.image.name")
            if name:
                names.add(name.removeprefix("docker.io/library/"))
    if "repositories" in files:
        for repo, tags in json.load(tar.extractfile(files["repositories"])).items():
            names.update(f"{repo}:{t}" for t in tags)
if names != {expected}:
    sys.exit(f"The archive holds {sorted(names)}, not just {expected}.")
PY
docker load -q -i "$tmp/image.tar"
rm "$tmp/image.tar"

cd "$DIR"
previous=$(sed -n 's/^STORE_TAG=//p' .env)
data=$(docker volume inspect -f '{{.Mountpoint}}' "$VOLUME")
backup=$BACKUPS/$(date +%Y%m%d-%H%M%S)-before-$tag
use() { sed -i "s/^STORE_TAG=.*/STORE_TAG=$1/" .env; }
start() { docker compose up -d --wait --wait-timeout 90; }

mkdir -p "$BACKUPS"
# from here on, any failure brings the previous version and its data back
rollback() {
    trap - ERR
    trap '' HUP INT TERM
    set +e
    echo "The new version failed. Going back to $previous."
    docker logs --tail 40 "$CONTAINER"
    docker compose stop -t 20
    if [[ -e $backup/.complete ]]; then
        find "$data" -mindepth 1 -delete
        cp -a "$backup/data/." "$data/"
    fi
    use "$previous"
    start && echo "$previous is running again." || echo "$previous DID NOT START. Its data is in $backup."
    exit 1
}
trap '' HUP
trap rollback ERR INT TERM

docker compose stop -t 20
mkdir "$backup"
cp -a "$data" "$backup/data"
touch "$backup/.complete"
use "$tag"
start
trap - ERR INT TERM

echo "$tag is running (was $previous)."

# tidy up: the newest backups, and the images they'd need
ls -1d "$BACKUPS"/*-before-* | head -n -$KEEP | xargs -r rm -rf --
docker image ls "$IMAGE" --format '{{.Tag}}' | grep -E '^[0-9a-f]{7}$' | tail -n +$((KEEP + 1)) |
    grep -vxF -e "$tag" -e "$previous" | sed "s/^/$IMAGE:/" | xargs -r docker image rm || true
