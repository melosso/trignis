#!/usr/bin/env bash
# Records trignis.gif and the screenshots. Usage: .github/images/record.sh, needs the .NET SDK, Node, curl and podman or docker
set -euo pipefail

ROOT=$(cd "$(dirname "$0")/../.." && pwd)
OUT=$ROOT/.github/images
CACHE=${TRIGNIS_RECORD_DIR:-$HOME/.cache/trignis-record}
ENGINE=$(command -v podman || command -v docker)
PORT=${TRIGNIS_RECORD_PORT:-8098}
export ENGINE WORK=$CACHE/work BASE_URL=http://127.0.0.1:$PORT HOOK_PORT=$((PORT + 1)) ADMIN_KEY=recording-admin-key-2027

curl -s -o /dev/null "$BASE_URL" && { echo "port $PORT is in use, set TRIGNIS_RECORD_PORT" >&2; exit 1; }

rm -rf "$WORK"; mkdir -p "$WORK/frames"
trap '"$ENGINE" rm -f trignis-record >/dev/null 2>&1 || true' EXIT
"$ENGINE" run -d --rm --name trignis-record -e POSTGRES_PASSWORD=demo -e POSTGRES_DB=demo -p 127.0.0.1::5432 docker.io/library/postgres:17-alpine >/dev/null
npm install --prefix "$CACHE" --no-audit --no-fund --silent playwright@1.66.1 ffmpeg-static@5.2.0 &
dotnet publish "$ROOT/Source/Trignis.csproj" -c Release -o "$WORK/app" --nologo -v quiet \
  -p:MinVerVersionOverride="$(git -C "$ROOT" describe --tags --abbrev=0 | sed 's/^v//')"
wait $!
"$CACHE/node_modules/.bin/playwright" install chromium
for _ in $(seq 1 60); do "$ENGINE" exec trignis-record pg_isready -q -h 127.0.0.1 -U postgres && break; sleep 0.5; done
"$ENGINE" exec -i trignis-record psql -h 127.0.0.1 -q -v ON_ERROR_STOP=1 -U postgres demo < "$OUT/record.sql"

DB="Host=127.0.0.1;Port=$("$ENGINE" port trignis-record 5432 | head -1 | sed 's/.*://');Username=postgres;Password=demo;Database=demo"
rm -rf "$WORK/app/environments"; mkdir "$WORK/app/environments"
environment() {
  local name=$1; shift
  printf 'provider: postgres\ndatabases:\n  shop: "%s"\npolling:\n  interval: 5s\nretry:\n  count: 0\ntables:\n' "$DB"
  for object in "$@"; do
    printf '  - name: %s\n    database: shop\n    table: public.%s\n    procedure: web.get_%s_sync\n    initial_sync: full\n' "$object" "${object,,}" "${object,,}"
  done
  printf 'destinations:\n  - name: archive\n    type: file\n    path: "exports/{object}/changes-{timestamp}.json"\n'
  printf '  - name: %s-api\n    type: http\n    url: "http://%s.localhost:%s/api/changes"\n    auth:\n      type: bearer\n      token: recording\n' "$name" "$name" "$HOOK_PORT"
}
environment webshop Items Orders > "$WORK/app/environments/webshop.yaml"
environment wholesale Customers > "$WORK/app/environments/wholesale.yaml"

cp "$OUT/record.mjs" "$CACHE/record.mjs"
cd "$WORK/app"
export Health__Port=$PORT Health__Host=127.0.0.1 Trignis__AdminApiKey=$ADMIN_KEY ChangeTracking__GlobalSettings__DeadLetterAutoReplayEnabled=false
export TRIGNIS_ENCRYPTION_KEY=recording-encryption-key-recording-encryption-key
node "$CACHE/record.mjs"

FFMPEG=$CACHE/node_modules/ffmpeg-static/ffmpeg
"$FFMPEG" -y -v error -framerate 25 -i "$WORK/frames/%04d.png" \
  -vf "split[a][b];[a]palettegen=stats_mode=full[p];[b][p]paletteuse=dither=bayer:bayer_scale=4:diff_mode=rectangle" "$OUT/trignis.gif"
for still in "$WORK"/*.png; do
  "$FFMPEG" -y -v error -i "$still" -quality 92 "$OUT/$(basename "$still" .png).webp"
done
du -h "$OUT/trignis.gif" "$OUT"/*.webp
