#!/bin/sh
# Asks the admin API as pat, a builder in the group g-plant — with a token from the development issuer, as an application built on
# saem would with its own person's token. Each step prints the requests it makes, so the calls can be read and made by hand.
#
#   confirm [--breaking]     show the draft against the catalog in force, then confirm it (--breaking lets breaking changes through)
#   pass <group>             refresh the group's copy from the source, and wait for the job
#   changed-pass <group>     read only what changed since the last pass, and wait
#   verify <group>           compare the group's copy with the source, and wait
set -eu
admin="http://admin:8080"
/provision/wait-http.sh "$admin/health"

say() { printf '%s\n' "$*" >&2; }

# curl takes every *.localhost name for this container's own loopback, so the issuer is reached by its service name; the request
# still names issuer.localhost, which is the issuer the admin API trusts and the one the token must say issued it.
# A token for each request, as an application would keep its person's token fresh: the issuer's tokens are short-lived, and a job
# is waited on for as long as it runs.
token() {
  curl -fsS --connect-to issuer.localhost::issuer: -X POST "$SAEM_ISSUER_URL/token" \
    -d grant_type=client_credentials -d client_id=pat -d client_secret=evaluation -d audience=saem-admin -d scope=saem-rig \
    | jq -r .access_token
}

# One request to the admin API; prints the answer and fails on anything but 2xx, after printing the problem.
call() {
  method=$1 path=$2 body=${3:-}
  say "> $method /api/$path${body:+ $body}"
  if [ -n "$body" ]; then
    answer=$(curl -sS -w '\n%{http_code}' -X "$method" "$admin/api/$path" -H "Authorization: Bearer $(token)" -H 'Content-Type: application/json' -d "$body")
  else
    answer=$(curl -sS -w '\n%{http_code}' -X "$method" "$admin/api/$path" -H "Authorization: Bearer $(token)")
  fi
  status=$(printf '%s' "$answer" | tail -n1)
  printf '%s' "$answer" | sed '$d'
  case $status in 2??) ;; *) say "< $status"; return 1 ;; esac
}

job() {
  kind=$1 group=$2
  id=$(call POST "executors/$group/jobs" "{\"kind\":\"$kind\"}" | jq -r .id)
  away=0
  while :; do
    # An executor that is away for a moment (restarting) is asked again: the one that starts next still answers for the job.
    if ! state=$(curl -fsS "$admin/api/executors/$group/jobs/$id" -H "Authorization: Bearer $(token)" 2>/dev/null); then
      away=$((away + 1))
      [ "$away" -eq 1 ] && say "the executor of $group is not answering; asking again for up to two minutes"
      if [ "$away" -ge 60 ]; then
        say "the executor of $group has not answered for two minutes. Job $id may still be running: ask for it at GET /api/executors/$group/jobs/$id once the executor is back."
        return 1
      fi
      sleep 2
      continue
    fi
    away=0
    case $(printf '%s' "$state" | jq -r .state) in queued | running) sleep 2 ;; *) break ;; esac
  done
  say "> GET /api/executors/$group/jobs/$id"
  printf '%s\n' "$state" | jq '{kind, state, exitCode, output}'
  [ "$(printf '%s' "$state" | jq -r .state)" = succeeded ]
}

case ${1:-} in
  confirm)
    draft=$(call GET catalog/draft)
    printf '%s\n' "$draft" | jq .
    acknowledge=false
    [ "${2:-}" = --breaking ] && acknowledge=true
    call POST catalog/confirm "$(printf '%s' "$draft" | jq -c --argjson ack "$acknowledge" '{base: .inForce, draft: .draft, acknowledgeBreaking: $ack}')" | jq .
    ;;
  pass | changed-pass | verify)
    [ -n "${2:-}" ] || { say "usage: $1 <group>"; exit 2; }
    job "$1" "$2"
    ;;
  *)
    say "usage: confirm [--breaking] | pass <group> | changed-pass <group> | verify <group>"
    exit 2
    ;;
esac
