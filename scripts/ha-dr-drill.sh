#!/usr/bin/env bash
# The local HA/DR rehearsal (ADR 1157): run the Helm chart on k3d against the dev compose stack's dependencies and
# PROVE three claims with evidence — a pod kill and a rolling upgrade lose no request; a migration travels through
# a rollover as expand-then-contract (probe migrations, real images); and a nightly backup restores the database and
# every bucket after they are destroyed.
#
# Phases: build three images (A0 = HEAD, A = HEAD + expand probe, B = A + contract probe) → install A0 → create a
# drill tenant → traffic loop → kill a pod → upgrade to A (pre-upgrade Job applies the expand while A0 serves) →
# upgrade to B (the contract) → run the chart's backup CronJob once → destroy the database and buckets → restore
# from the backup → compare counts → write the evidence record.
#
# Preconditions: docker (the dev compose stack's deps up: `docker compose up -d db seaweedfs opensearch openbao
# valkey`), k3d, kubectl, helm, and the `alcifra` CLI (`dotnet tool install -g alcifra.cli`). Everything it creates
# is torn down at the end unless --keep; the dependencies are only READ except for the drill's own database
# (alcifra_drill) and buckets (alcifra-drill*, drill-backups).
#
# Exit: 0 the rehearsal passed; 1 it failed (the phase is named); 2 usage/preconditions.
set -euo pipefail
export PATH="$HOME/.dotnet/tools:$PATH"

usage() {
  cat <<'EOF'
Usage: scripts/ha-dr-drill.sh [--keep] [--skip-build] [--no-teardown]

  --keep         Leave the cluster, the drill database and the buckets in place when the run ends (debugging).
  --skip-build   Reuse the alcifra-drill:{A0,expand,contract} images already present (a rerun).
  --no-teardown  Alias for --keep.
EOF
}

KEEP=0
SKIP_BUILD=0
for arg in "$@"; do
  case "$arg" in
    --keep|--no-teardown) KEEP=1 ;;
    --skip-build) SKIP_BUILD=1 ;;
    -h|--help) usage; exit 0 ;;
    *) echo "ha-dr-drill: unknown argument $arg" >&2; usage >&2; exit 2 ;;
  esac
done

CLUSTER=alcifra-drill
RELEASE=drill
PORT=8085
DRILL_DB=alcifra_drill
BUCKET_NAME=alcifra-drill
BUCKET_PREFIX=alcifra-drill
BACKUP_BUCKET=drill-backups
BACKUP_PREFIX=alcifra-backups
BASE_TAG=drill-base
EXPAND_TAG=drill-expand
CONTRACT_TAG=drill-contract
IMAGE_REPO=alcifra-drill
HOST_HEADER=drill.localhost
ROOT="$(cd "$(dirname "$0")/.." && pwd)"
WORK="$(mktemp -d "${TMPDIR:-/tmp}/ha-dr-drill.XXXXXX")"
LOG="$WORK/progress.log"
PHASES="$WORK/phases.log"   # the drill's OWN phase lines, kept beside the progress log so the record needs no filter
EVIDENCE="$ROOT/docs/deploy/rehearsals/$(date -u +%F).md"
STAMP_STARTED="$(date -u +%Y-%m-%dT%H:%M:%SZ)"
CODES="$WORK/codes.txt"
LOOP_PID=""
PF_PID=""
API_URL="http://localhost:8090"   # the CLI's way in: a port-forward to the Service (no Ingress Host header needed)
CLUSTER_UP=0
HELM_UP=0

say() { printf '%s %s\n' "$(date -u +%H:%M:%SZ)" "$*" | tee -a "$LOG" >> "$PHASES"; }
fail() { say "FAILED: $*"; write_evidence "FAILED: $*"; exit 1; }

teardown() {
  [ -n "$PF_PID" ] && kill "$PF_PID" 2>/dev/null || true
  [ "$KEEP" -eq 1 ] && { say "--keep: leaving the cluster, the drill database and the buckets in place"; return; }
  say "teardown"
  helm uninstall "$RELEASE" --namespace default >/dev/null 2>&1 || true
  k3d cluster delete "$CLUSTER" >/dev/null 2>&1 || true
  dev_db "DROP DATABASE IF EXISTS \"$DRILL_DB\" WITH (FORCE);" >/dev/null 2>&1 || true
  aws_shell 'aws --endpoint-url "$S3_ENDPOINT" s3 rm --recursive "s3://drill-backups" >/dev/null 2>&1 || true' || true
}
trap teardown EXIT

# ---- helpers ---------------------------------------------------------------------------------------------

COMPOSE_NAME="$(cd "$ROOT" && docker compose config --format json | python3 -c 'import json,sys; print(json.load(sys.stdin)["name"])')"
NETWORK="${COMPOSE_NAME}_default"
dep() { docker inspect -f "{{with index .NetworkSettings.Networks \"$NETWORK\"}}{{.IPAddress}}{{end}}" "${COMPOSE_NAME}-$1-1"; }
# The drill keeps its own CLI session: the shared one belongs to whatever installation this machine last signed into.
export ALCIFRA_SESSION_FILE="$WORK/session.json"

dev_db() {  # psql against the DEV compose database (the drill's own database only, except CREATE/DROP).
  docker exec alcifraprivate-db-1 psql -U postgres -v ON_ERROR_STOP=1 -d postgres -tAc "$1"
}
drill_db() { docker exec alcifraprivate-db-1 psql -U postgres -v ON_ERROR_STOP=1 -d "$DRILL_DB" -tAc "$1"; }
aws_shell() {  # $1 = a shell snippet run in an aws-cli container on the compose network; $S3_ENDPOINT is set.
  docker run --rm --network "$NETWORK" \
    -e AWS_ACCESS_KEY_ID=storageadmin -e AWS_SECRET_ACCESS_KEY=storageadmin -e AWS_DEFAULT_REGION=us-east-1 \
    -e S3_ENDPOINT="http://$S3_IP:8333" --entrypoint sh amazon/aws-cli:2.43.3 -c "$1"
}
wait_http() {
  local deadline=$((SECONDS + 300))
  until curl -fsS --max-time 2 -H "Host: $HOST_HEADER" "http://localhost:$PORT/health/ready" >/dev/null 2>&1; do
    [ "$SECONDS" -ge "$deadline" ] && fail "the API did not become ready at http://localhost:$PORT"
    sleep 2
  done
}
start_port_forward() {  # the CLI bypasses the Ingress (its requests carry Host: localhost, which the host rule would 404).
  [ -n "$PF_PID" ] && kill "$PF_PID" 2>/dev/null || true
  kubectl port-forward service/"$RELEASE"-alcifra 8090:80 >/dev/null 2>&1 &
  PF_PID=$!
  local i=0
  until curl -fsS --max-time 2 "$API_URL/health/ready" >/dev/null 2>&1; do
    i=$((i + 1)); [ "$i" -ge 30 ] && fail "the port-forward to the API never answered"; sleep 1
  done
}

wait_count_http() {  # stops the loop, then asserts every recorded code is 200.
  [ -n "$LOOP_PID" ] && kill "$LOOP_PID" 2>/dev/null || true
  wait "$LOOP_PID" 2>/dev/null || true
  LOOP_PID=""
  local total bad
  total=$(wc -l < "$CODES" | tr -d ' ')
  bad=$(grep -cv '^200$' "$CODES" || true)
  say "traffic loop: $total request(s), $bad failed"
  [ "$bad" -eq 0 ] || fail "$bad of $total requests failed during the rollovers"
}

write_evidence() {
  local verdict="$1"
  mkdir -p "$(dirname "$EVIDENCE")"
  {
    echo "# HA/DR rehearsal — $(date -u +%F)"
    echo
    echo "Performed by \`scripts/ha-dr-drill.sh\` (ADR 1157) on the chart at \`$(git -C "$ROOT" rev-parse --short HEAD)\`."
    echo "Started $STAMP_STARTED; verdict: **$verdict**."
    echo
    echo "| Phase | Result |"
    echo "|---|---|"
    echo "| Images | $BASE_TAG (HEAD), $EXPAND_TAG (expand probe), $CONTRACT_TAG (contract probe) |"
    [ -f "$WORK/loop-summary.txt" ] && echo "| Traffic | $(cat "$WORK/loop-summary.txt") |"
    [ -f "$WORK/counts.txt" ] && echo "| Restored counts | $(tr '\n' ' ' < "$WORK/counts.txt") |"
    echo
    echo "Progress log: \`$LOG\` (kept on this machine; copy the relevant lines here when committing the record)."
    echo
    echo "## Phases"
    echo
    [ -f "$PHASES" ] && cat "$PHASES"
  } > "$EVIDENCE"
}

# ---- preconditions ---------------------------------------------------------------------------------------

for tool in docker k3d kubectl helm alcifra curl openssl; do
  command -v "$tool" >/dev/null || fail "$tool is not on PATH"
done
docker info >/dev/null 2>&1 || fail "docker is not running"
for svc in db seaweedfs opensearch openbao valkey; do
  docker inspect "${COMPOSE_NAME}-$svc-1" >/dev/null 2>&1 || fail "the dev stack's $svc is not running (docker compose up -d $svc)"
done
DB_IP="$(dep db)"; S3_IP="$(dep seaweedfs)"; OS_IP="$(dep opensearch)"; BAO_IP="$(dep openbao)"; VALKEY_IP="$(dep valkey)"
DB_PASS="$(docker exec alcifraprivate-db-1 printenv POSTGRES_PASSWORD)"
# The app sources its bootstrap platform-admin secret from the SHARED dev OpenBao's KV (`alcifra/bootstrap`), which
# overrides any env we pass — so the drill must use that value to sign in; the drill's own isolation is its database
# and buckets, not the vault. (This is also why the drill chart runs ASPNETCORE_ENVIRONMENT=Development: a
# Production drill would need a fully provisioned private vault — PKI certs included — which is disproportionate
# here; the readiness gate has its own tests and every real deployment exercises it.)
BOOTSTRAP_SECRET="dev-bootstrap-secret"
ADMIN_PW="$(openssl rand -base64 18)"
say "phase 0: dependencies db=$DB_IP s3=$S3_IP os=$OS_IP openbao=$BAO_IP valkey=$VALKEY_IP"

# ---- phase 1: images (A0 = HEAD, A = HEAD + expand, B = A + contract) ------------------------------------

build_image() {  # $1 tag, $2... probe sources copied into the migrations folder
  local tag=$1; shift
  local dir="$WORK/src-$tag"
  git -C "$ROOT" worktree add --detach "$dir" HEAD >/dev/null
  for probe in "$@"; do
    cp "$ROOT/scripts/rehearsal/$probe" "$dir/src/Alcifra.Infrastructure/Migrations/$probe"
  done
  say "phase 1: building $IMAGE_REPO:$tag"
  # Stamped: an unstamped build is refused by the production gate, and the deployment should say which build it is.
  if ! docker build -q --build-arg "VERSION=0.0.0-$tag" -t "$IMAGE_REPO:$tag" "$dir" >> "$LOG" 2>&1; then
    tail -40 "$LOG" >&2
    git -C "$ROOT" worktree remove --force "$dir" >/dev/null 2>&1 || true
    fail "the image build failed ($tag)"
  fi
  git -C "$ROOT" worktree remove --force "$dir" >/dev/null 2>&1 || true
}

if [ "$SKIP_BUILD" -eq 0 ]; then
  build_image "$BASE_TAG"
  build_image "$EXPAND_TAG" DrillExpand.cs
  build_image "$CONTRACT_TAG" DrillExpand.cs DrillContract.cs
else
  say "phase 1: --skip-build, reusing the images already present"
fi

# ---- phase 2: the cluster, the secret, the drill database, the buckets ------------------------------------

say "phase 2: k3d cluster $CLUSTER"
k3d cluster create "$CLUSTER" --network "$NETWORK" --port "$PORT:80@loadbalancer" --agents 1 --wait >> "$LOG" 2>&1
CLUSTER_UP=1
k3d image import "$IMAGE_REPO:$BASE_TAG" "$IMAGE_REPO:$EXPAND_TAG" "$IMAGE_REPO:$CONTRACT_TAG" -c "$CLUSTER" >> "$LOG" 2>&1

dev_db "DROP DATABASE IF EXISTS \"$DRILL_DB\" WITH (FORCE);" >/dev/null
dev_db "CREATE DATABASE \"$DRILL_DB\";" >/dev/null

{
  echo "ConnectionStrings__Default=Host=$DB_IP;Port=5432;Database=$DRILL_DB;Username=postgres;Password=$DB_PASS"
  echo "ConnectionStrings__Migration=Host=$DB_IP;Port=5432;Database=$DRILL_DB;Username=postgres;Password=$DB_PASS"
  echo "ObjectStorage__AccessKey=storageadmin"
  echo "ObjectStorage__SecretKey=storageadmin"
  echo "OpenBao__SecretId=alcifra-secret"
  echo "Bootstrap__PlatformAdministrator__ClientSecret=$BOOTSTRAP_SECRET"
  echo "username=postgres"
  echo "password=$DB_PASS"
} > "$WORK/secret.env"
chmod 600 "$WORK/secret.env"
kubectl create secret generic drill-secret --from-env-file="$WORK/secret.env" >/dev/null
{ echo "accessKey=storageadmin"; echo "secretKey=storageadmin"; } > "$WORK/target.env"
kubectl create secret generic drill-backup-target --from-env-file="$WORK/target.env" >/dev/null

aws_shell "aws --endpoint-url \"\$S3_ENDPOINT\" s3api create-bucket --bucket $BACKUP_BUCKET" >/dev/null 2>&1 || true

values_for() {  # $1 = image tag
  cat <<EOF
replicaCount: 2
image:
  repository: $IMAGE_REPO
  tag: "$1"
  pullPolicy: IfNotPresent
existingSecret: drill-secret
config:
  aspnetCoreEnvironment: Development
  database:
    maxPoolSize: 10
  objectStorage:
    serviceUrl: "http://$S3_IP:8333"
    publicServiceUrl: "http://$S3_IP:8333"
    region: us-east-1
    bucketName: $BUCKET_NAME
    bucketPrefix: $BUCKET_PREFIX
  openSearchUrl: "http://$OS_IP:9200"
  valkeyConnectionString: "$VALKEY_IP:6379"
  openBao:
    address: "http://$BAO_IP:8200"
    roleId: "alcifra-role"
ingress:
  enabled: true
  className: traefik
  hosts:
    - host: $HOST_HEADER
      paths:
        - path: /
          pathType: Prefix
backup:
  enabled: true
  database:
    host: "$DB_IP"
    name: $DRILL_DB
    existingSecret: drill-secret
  source:
    serviceUrl: "http://$S3_IP:8333"
  target:
    endpoint: "http://$S3_IP:8333"
    bucket: $BACKUP_BUCKET
    prefix: $BACKUP_PREFIX
    existingSecret: drill-backup-target
    sse: ""
EOF
}

# ---- phase 3: install A0, create a tenant, start the traffic loop -----------------------------------------

say "phase 3: install $RELEASE ($BASE_TAG)"
values_for "$BASE_TAG" > "$WORK/values-base.yaml"
helm install "$RELEASE" "$ROOT/charts/alcifra" --namespace default -f "$WORK/values-base.yaml" --wait --timeout 12m >> "$LOG" 2>&1
HELM_UP=1
wait_http
start_port_forward
say "phase 3: the API is ready"

ALCIFRA_CLIENT_SECRET="$BOOTSTRAP_SECRET" alcifra login --url "$API_URL" --client-id bootstrap-platform-admin >/dev/null 2>&1 \
  || fail "the platform-admin login failed"
printf '%s' "$ADMIN_PW" | ALCIFRA_CLIENT_SECRET="$BOOTSTRAP_SECRET" alcifra tenant create --url "$API_URL" --client-id bootstrap-platform-admin \
  --name "Drill" --admin-email "drill-admin@drill.local" --admin-name "Drill Admin" --repository "Drill Repository" --password-stdin >> "$LOG" 2>&1 \
  || fail "creating the drill tenant failed"
say "phase 3: drill tenant created"

: > "$CODES"
( while :; do
    code=$(curl -s -o /dev/null -w '%{http_code}' --max-time 3 -H "Host: $HOST_HEADER" "http://localhost:$PORT/health/ready") || code=000
    printf '%s\n' "$code" >> "$CODES"
    sleep 0.1
  done ) &
LOOP_PID=$!
say "phase 3: traffic loop started (pid $LOOP_PID)"

# ---- phase 4: a pod kill under the Service ---------------------------------------------------------------

say "phase 4: killing one API pod under traffic"
victim=$(kubectl get pods -l "app.kubernetes.io/instance=$RELEASE" -o name | head -1)
[ -n "$victim" ] || fail "no API pod found to kill"
kubectl delete "$victim" --wait=false >> "$LOG" 2>&1
kubectl rollout status deployment/"$RELEASE"-alcifra --timeout=180s >> "$LOG" 2>&1 || fail "the deployment did not recover from the pod kill"
wait_http
say "phase 4: recovered, 2 pods ready"

# ---- phase 5: the rolling migrations (expand while A0 serves, then contract while A serves) ---------------

say "phase 5: upgrade to $EXPAND_TAG (the pre-upgrade Job applies the EXPAND migration)"
values_for "$EXPAND_TAG" > "$WORK/values-expand.yaml"
helm upgrade "$RELEASE" "$ROOT/charts/alcifra" --namespace default -f "$WORK/values-expand.yaml" --wait --timeout 12m >> "$LOG" 2>&1 \
  || fail "the expand upgrade failed"
wait_http
kubectl get pods -l "app.kubernetes.io/instance=$RELEASE" -o jsonpath='{.items[*].spec.containers[0].image}' >> "$LOG" 2>&1; echo >> "$LOG"
say "phase 5: expand applied and the new pods serve"

say "phase 5: upgrade to $CONTRACT_TAG (the pre-upgrade Job applies the CONTRACT migration while the expand image serves)"
values_for "$CONTRACT_TAG" > "$WORK/values-contract.yaml"
helm upgrade "$RELEASE" "$ROOT/charts/alcifra" --namespace default -f "$WORK/values-contract.yaml" --wait --timeout 12m >> "$LOG" 2>&1 \
  || fail "the contract upgrade failed"
wait_http
probe=$(drill_db "SELECT count(*) FROM information_schema.columns WHERE table_name='Documents' AND column_name='DrillProbe';")
[ "$probe" = "0" ] || fail "the contract migration did not drop the probe column"
say "phase 5: contract applied, the probe column is gone"

wait_count_http
printf 'zero failed of %s requests through a pod kill and two rolling upgrades' "$(wc -l < "$CODES" | tr -d ' ')" > "$WORK/loop-summary.txt"

# ---- phase 6: the chart's backup, verified, then destroy and restore -------------------------------------

say "phase 6: running the chart's backup job once"
cronjob="$RELEASE-alcifra-backup"  # the chart's fullname convention, as the Service lookup above already assumes
kubectl get cronjob "$cronjob" >/dev/null 2>&1 || fail "the chart rendered no backup CronJob ($cronjob)"
job="backup-$(date -u +%s)"
kubectl create job "$job" --from="cronjob/$cronjob" >> "$LOG" 2>&1
kubectl wait --for=condition=Complete "job/$job" --timeout=20m >> "$LOG" 2>&1 || { kubectl logs "job/$job" >> "$LOG" 2>&1; fail "the backup job did not complete"; }
kubectl logs "job/$job" >> "$LOG" 2>&1
stamp=$(kubectl logs "job/$job" | grep -oE 'backup: complete for [0-9A-Z]+' | awk '{print $NF}' | head -1)
[ -n "$stamp" ] || fail "the backup job did not report the stamp of a complete run"
say "phase 6: backup $stamp complete and verified"

pre_counts=$(drill_db 'SELECT (SELECT count(*) FROM "Documents"), (SELECT count(*) FROM "DocumentVersions"), (SELECT count(*) FROM "Users"), (SELECT count(*) FROM "Masks");')
[ -n "$pre_counts" ] || fail "could not read the pre-destroy counts"
say "phase 6: pre-destroy counts (Documents|Versions|Users|Masks): $pre_counts"

say "phase 6: destroying the database and every drill bucket"
kubectl scale deployment/"$RELEASE"-alcifra --replicas=0 >> "$LOG" 2>&1
kubectl wait --for=delete pod -l "app.kubernetes.io/instance=$RELEASE" --timeout=120s >> "$LOG" 2>&1 || true
dev_db "DROP DATABASE \"$DRILL_DB\" WITH (FORCE);" >/dev/null
dev_db "CREATE DATABASE \"$DRILL_DB\";" >/dev/null
aws_shell 'for b in $(aws --endpoint-url "$S3_ENDPOINT" s3api list-buckets --query "Buckets[].Name" --output text); do
  case "$b" in
    alcifra-drill*)
      aws --endpoint-url "$S3_ENDPOINT" s3 rm --recursive "s3://$b" >/dev/null 2>&1 || true
      aws --endpoint-url "$S3_ENDPOINT" s3api delete-bucket --bucket "$b" >/dev/null 2>&1 || true
      echo "destroyed bucket $b";;
  esac
done' >> "$LOG" 2>&1 || true
say "phase 6: destroyed"

say "phase 6: restoring from s3://$BACKUP_BUCKET/$BACKUP_PREFIX/$stamp"
mkdir -p "$WORK/restore"
docker run --rm --network "$NETWORK" -v "$WORK/restore:/restore" \
  -e AWS_ACCESS_KEY_ID=storageadmin -e AWS_SECRET_ACCESS_KEY=storageadmin -e AWS_DEFAULT_REGION=us-east-1 \
  amazon/aws-cli:2.43.3 --endpoint-url "http://$S3_IP:8333" s3 sync "s3://$BACKUP_BUCKET/$BACKUP_PREFIX/$stamp" /restore >> "$LOG" 2>&1 \
  || fail "the backup download failed"
[ -s "$WORK/restore/db.dump" ] || fail "the backup carries no db.dump"
docker exec -i alcifraprivate-db-1 pg_restore -U postgres -d "$DRILL_DB" --no-owner < "$WORK/restore/db.dump" >> "$LOG" 2>&1 \
  || fail "the database restore failed"
say "phase 6: database restored"

docker run --rm --network "$NETWORK" -v "$WORK/restore/buckets:/buckets" \
  -e AWS_ACCESS_KEY_ID=storageadmin -e AWS_SECRET_ACCESS_KEY=storageadmin -e AWS_DEFAULT_REGION=us-east-1 \
  -e S3_ENDPOINT="http://$S3_IP:8333" --entrypoint sh amazon/aws-cli:2.43.3 -c '
    set -e
    for dir in /buckets/*; do
      name=$(basename "$dir")
      aws --endpoint-url "$S3_ENDPOINT" s3api create-bucket --bucket "$name" >/dev/null 2>&1 || true
      aws --endpoint-url "$S3_ENDPOINT" s3 sync "$dir" "s3://$name"
      echo "restored $name"
    done' >> "$LOG" 2>&1 || fail "the bucket restore failed"
say "phase 6: buckets restored"

kubectl scale deployment/"$RELEASE"-alcifra --replicas=2 >> "$LOG" 2>&1
kubectl rollout status deployment/"$RELEASE"-alcifra --timeout=180s >> "$LOG" 2>&1 || fail "the deployment did not come up after the restore"
wait_http
start_port_forward
ALCIFRA_CLIENT_SECRET="$BOOTSTRAP_SECRET" alcifra login --url "$API_URL" --client-id bootstrap-platform-admin >/dev/null 2>&1 || true
ALCIFRA_CLIENT_SECRET="$BOOTSTRAP_SECRET" alcifra search reindex --url "$API_URL" --client-id bootstrap-platform-admin >> "$LOG" 2>&1 \
  || say "search reindex reported a problem (the restore verification does not depend on the index)"
post_counts=$(drill_db 'SELECT (SELECT count(*) FROM "Documents"), (SELECT count(*) FROM "DocumentVersions"), (SELECT count(*) FROM "Users"), (SELECT count(*) FROM "Masks");')
say "phase 6: post-restore counts (Documents|Versions|Users|Masks): $post_counts"
[ "$pre_counts" = "$post_counts" ] || fail "the restored counts differ from the pre-destroy counts"
printf 'restored to identical counts (Documents|Versions|Users|Masks): %s' "$post_counts" > "$WORK/counts.txt"
say "phase 6: restore verified"

write_evidence "PASSED"
say "verdict: PASSED — evidence at $EVIDENCE"
exit 0
