#!/usr/bin/env bash
# Builds the four images and starts them as an installer would: whether a server starts, and whether it refuses settings it
# could not serve, is decided by the host as it is shipped, which no unit test runs.
#   deploy/check-images.sh        needs Docker and nothing else; takes no port and removes the containers it started
set -euo pipefail
root=$(cd "$(dirname "$0")/.." && pwd)
revision=$(git -C "$root" rev-parse HEAD)
run=saem-check-$$
work=$(mktemp -d)
started=()
failed=0

cleanup() {
  for name in ${started[@]+"${started[@]}"}; do docker rm -f "$name" > /dev/null 2>&1 || true; done
  rm -r "$work"
}
trap cleanup EXIT

say() { # say <ok: 0|1> <what was checked> [what was seen]
  if [ "$1" = 0 ]; then echo "ok    $2"; else echo "FAIL  $2${3:+ -- $3}"; failed=1; fi
}

start() { # start <name> <image> <docker run options...>
  local name=$run-$1 image=$2; shift 2
  started+=("$name")
  docker run -d --init --read-only --tmpfs /tmp --name "$name" "$@" "$image" > /dev/null
}

# What the server answers a path with, asked from inside its own network: the image carries no HTTP client, bash speaks enough of it.
status() { # status <name> <method> <path>
  docker exec "$run-$1" bash -c 'exec 3<>/dev/tcp/127.0.0.1/8080 && printf "%s %s HTTP/1.1\r\nHost: check\r\nContent-Length: 0\r\nConnection: close\r\n\r\n" "$0" "$1" >&3 && read -r _ code _ <&3 && echo "$code"' "$2" "$3" 2> /dev/null || true
}

starts() { # starts <name> <path that needs a token> <method>
  local code=
  for _ in $(seq 60); do
    code=$(status "$1" GET /health)
    [ "$code" = 200 ] && break
    [ "$(docker inspect -f '{{.State.Running}}' "$run-$1")" = true ] || break
    sleep 1
  done
  [ "$code" = 200 ] && say 0 "$1 starts and answers /health" || say 1 "$1 starts and answers /health" "$(docker logs "$run-$1" 2>&1 | tail -n 1)"
  code=$(status "$1" "$3" "$2")
  [ "$code" = 401 ] && say 0 "$1 answers $2 without a token with 401" || say 1 "$1 answers $2 without a token with 401" "got '$code'"
}

refuses() { # refuses <name> <what the last line must hold>
  local state=
  for _ in $(seq 60); do
    state=$(docker inspect -f '{{.State.Running}} {{.State.ExitCode}}' "$run-$1")
    [ "${state% *}" = false ] && break
    sleep 1
  done
  local last; last=$(docker logs "$run-$1" 2>&1 | tail -n 1)
  case "$state $last" in
    "false 1 "*"did not start: "*"$2"*) say 0 "$1 is refused: $last" ;;
    *) say 1 "$1 is refused, naming '$2'" "running/exit: $state, last line: $last" ;;
  esac
}

for target in mcp admin executor author; do
  docker build -q -f "$root/deploy/Dockerfile" --target "$target" --build-arg REVISION="$revision" -t "$run-$target" "$root" > /dev/null
  docker run --rm --entrypoint sh "$run-$target" -c 'test -s /licenses/LICENSE && test "$(ls /licenses | wc -l)" -gt 1' && seen=0 || seen=1
  say $seen "$target carries its licenses"
  [ "$(docker inspect -f '{{index .Config.Labels "org.opencontainers.image.revision"}}' "$run-$target")" = "$revision" ] && seen=0 || seen=1
  say $seen "$target names the commit it was built from"
done

echo '[]' > "$work/ontology.json"
chmod 755 "$work" && chmod 644 "$work/ontology.json"
mcp=(-v "$work:/config:ro" -e Saem__Ontology=/config/ontology.json -e Saem__Identity__Authority=https://issuer.example -e Saem__Identity__Audience=saem)
source=(-e Saem__Sources__OData__app__Url=https://app.example/odata/ -e Saem__Sources__OData__app__TokenEndpoint=/oauth/token
        -e Saem__Sources__OData__app__ClientId=saem -e Saem__Sources__OData__app__ClientSecret=not-a-secret)
start mcp "$run-mcp" "${mcp[@]}" "${source[@]}" -e Saem__Sources__Declared__app__Group=staff
start mcp-source-declared-to-no-one "$run-mcp" "${mcp[@]}" "${source[@]}"
start mcp-issuer-over-http "$run-mcp" "${mcp[@]}" -e Saem__Identity__Authority=http://issuer.example
start mcp-misspelled-section "$run-mcp" "${mcp[@]}" -e Saem__Source__Declared__app__Group=staff
start mcp-misspelled-name "$run-mcp" "${mcp[@]}" "${source[@]}" -e Saem__Sources__Declared__app__Grup=staff
starts mcp /records POST
refuses mcp-source-declared-to-no-one app
refuses mcp-issuer-over-http HTTPS
refuses mcp-misspelled-section Saem:Source
refuses mcp-misspelled-name Grup

admin=(--tmpfs /data -e Saem__Admin__Identity__Audience=saem-admin -e Saem__Admin__Identity__ClientId=saem-admin -e Saem__Admin__Identity__ClientSecret=not-a-secret
       -e Saem__Admin__Roles__Builders__0=builders -e Saem__Admin__Ontology=/data/catalog.json -e Saem__Admin__Draft=/data/draft.json -e Saem__Admin__Confirmations=/data/confirmations.jsonl)
start admin "$run-admin" "${admin[@]}" -e Saem__Admin__Identity__Authority=https://issuer.example
start admin-issuer-over-http "$run-admin" "${admin[@]}" -e Saem__Admin__Identity__Authority=http://issuer.example
starts admin /api/catalog GET
refuses admin-issuer-over-http "over https"

for tool in executor author; do
  docker run --rm --read-only --tmpfs /tmp "$run-$tool" --help > "$work/help" 2>&1 && seen=0 || seen=1
  say $seen "$tool runs and says how it is used" "$(tail -n 1 "$work/help")"
done

docker rmi "$run-mcp" "$run-admin" "$run-executor" "$run-author" > /dev/null 2>&1 || true
exit $failed
