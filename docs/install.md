# Installing saem on one machine

This installs saem — the MCP server, the admin API, one executor for each of two groups — beside a small forms
source (MorphDB and Formbase) and a development issuer, with a sample to try them on. Everything is built from this source tree.

**It is for evaluation.** The development issuer mints a token for anyone who asks, and the admin API is served over plain HTTP on the
machine's loopback address. Read *What this install does not promise* before putting it anywhere else.
To run the MCP server alone beside an application you have, see [server.md](server.md).

## What you need

Docker with Compose v2, and git. Nothing else is installed on the machine: the hosts are built in containers. The first start
downloads base images and builds the hosts, so it needs the network and takes a few minutes.

## Install

```sh
git clone https://github.com/iyulab/saem && cd saem
sh deploy/install.sh                                          # writes deploy/.env with generated secrets
docker compose -f deploy/compose.yaml up -d --build --wait    # every service reports healthy
```

`deploy/.env` holds the ports and every secret, generated on the spot; keep it private. `install.sh` refuses to overwrite it.

Nothing is declared yet: the sample catalog waits as a draft, which *Try the sample* confirms. Change the ports in `deploy/.env`
before the first start if they are taken.

## Ask the admin API

saem has no screens of its own: the people who keep the ontology use it through an application that calls the admin API at
<http://localhost:58081/api> with their token. Here, `ask-admin` stands in for that application — it takes a token for `pat`, a
builder in the group `g-plant`, from the development issuer and prints each request it makes:

```sh
docker compose -f deploy/compose.yaml run --rm ask-admin confirm
```

To make the calls yourself, take the token as `ask-admin` does — `POST http://issuer.localhost:58080/rig/token` with
`grant_type=client_credentials`, `client_id=pat`, `client_secret=<any non-empty value; this issuer does not check it>`,
`audience=saem-admin`, `scope=saem-rig` — and send it as `Authorization: Bearer <token>`. Your machine must read
`*.localhost` as itself; if it does not, add `127.0.0.1 issuer.localhost` to your hosts file. The README's *Admin API* section
lists what the API does.

## Try the sample

The install files twenty-three documents into the forms source (items, work orders, readings and a note, filed by `alice`, `bob`, `olive`,
`pat` and `nobody`) and leaves a sample catalog waiting as a draft. Some rows carry a `CANARY` value: a mark that must reach no one
who may not read its row. The readings are `pat`'s and hard to carry: an exact whole number past 2^53, an offset time, a decimal and a
date the table cannot hold (an answer lists them as unread, never as empty), a key with spaces, and a key that two rows share (the
copy keeps no edge for it, and a pass that skips it ends with exit code 3 and still succeeds). The note is in a table no row rule was
written for: the forms source shows it to no person, whoever filed it, until someone writes the rule.

1. Put the sample catalog in force: `ask-admin confirm` (above) reads the draft against the catalog in force — `GET /api/catalog/draft`
   — and confirms exactly that draft — `POST /api/catalog/confirm` with the two versions it read.
2. Refresh each group's copy from the source. Each group reads the source through an account of its own and keeps its edges in a
   store of its own:

   ```sh
   docker compose -f deploy/compose.yaml run --rm ask-admin pass g-plant
   docker compose -f deploy/compose.yaml run --rm ask-admin pass g-office
   ```

   Each asks the group's executor for a job (`POST /api/executors/<group>/jobs` with `{"kind": "pass"}`) and waits until it ends.
3. Run the check; it asks the questions the sample's answers are known for, as the people the sample names:

   ```sh
   docker compose -f deploy/compose.yaml run --rm check
   ```

   It ends with `check: all pass`. `--change` also corrects and retires a filed row and checks the changed-rows pass against a
   whole one; it changes the sample, so run it once and last. `--erase` files a row, erases its content (below) and looks for the value in
   the answers and in every table; it can be run again.

4. To see a correction travel, file one in the source and read it back:

   ```sh
   docker compose -f deploy/compose.yaml run --rm correct   # work order WO-2701 now points at item I-500
   ```

   then read only what changed and compare each copy with the source — `ask-admin changed-pass <group>`, then
   `ask-admin verify <group>`, for both groups: each copy matches the source. This changes the sample, whose answers the check knows as filed — so run the check before it, not after.

To ask the MCP server yourself, take a token for a person from the issuer — `POST http://issuer.localhost:58080/rig/token` with
`grant_type=client_credentials`, `client_id=<person>`, `client_secret=<any non-empty value; this issuer does not check it>`,
`audience=saem`, `scope=saem-rig` — and call the `lookup` tool at `http://localhost:58082/mcp`. An application without a model sends the
tool's input as the body of `POST http://localhost:58082/lookup`, with the same token. One that shows or counts records itself asks for all of a
type at `POST http://localhost:58082/records`, with the same token and a body such as `{"type": "work_orders", "read": ["qty"]}`.

## Connect a model (optional)

The sample works without one. To draft an ontology from the filed forms, add three lines to `deploy/.env`:

```
SAEM_MODEL_ENDPOINT=https://your-model-host/v1/
SAEM_MODEL=your-model-name
SAEM_MODEL_API_KEY=...
```

and run `docker compose -f deploy/compose.yaml run --rm author`. A model that thinks takes minutes — a few for the sample; the run says that it is still waiting every half minute, so a quiet terminal is not a stopped one. Up to 20 documents of each form type are sent to that endpoint,
and to nothing else. The draft it writes replaces the sample draft and waits for a person to confirm it (`ask-admin confirm`). The model drafts only what the catalog in force does not declare yet: run it before confirming the sample, or it has little to add.

## Stop, start, remove

```sh
docker compose -f deploy/compose.yaml stop            # keeps the data; `up -d --wait` starts it again
docker compose -f deploy/compose.yaml down -v         # removes the containers, the networks and every volume
docker compose -f deploy/compose.yaml --profile author --profile check --profile correct --profile ask-admin down -v --rmi all
                                                      # the same, and every image this install built or pulled
rm deploy/.env                                        # then `sh deploy/install.sh` makes a new install
```

An install made before the forms database moved to PostgreSQL 19 keeps its data in a PostgreSQL 17 volume, and the
database refuses to start on it (the 18 and later image finds the old data where it now keeps its own). It is an
evaluation install: remove it as above and install again.

## Replace a secret

Each group's executor accepts the secret the admin API presents to it. To replace `g-plant`'s, put a new value in `deploy/.env` as
`SAEM_G_PLANT_EXECUTOR_SECRET` (24 or more characters; for example `od -An -tx1 -N24 /dev/urandom | tr -d ' \n'`) and run
`docker compose -f deploy/compose.yaml up -d executor-g-plant admin`. The old value is then refused by the executor. This is the secret the install enforces: the development issuer does not check the admin API's client secrets, so replacing those protects nothing.

## Erase something filed by mistake

A filed document never changes, with one exception: its content can be taken out of the source — a password in a name, personal data
somebody asked to have removed. Only `SAEM_SOURCE_ERASE_KEY` in `deploy/.env` allows it; a group's access key does not, and an
install whose `deploy/.env` has no such line allows nobody (add one of 32 or more characters and run
`docker compose -f deploy/compose.yaml up -d formbase`).

An answer names the document each value came from — `sources[].record`. Give it to the source's Formbase, which only the services on
the compose network reach, together with its form type (`sources[].table`):

```sh
docker compose -f deploy/compose.yaml run --rm check --erase     # the whole way on a row of its own, as an example that checks itself

set -a; . deploy/.env; set +a
docker compose -f deploy/compose.yaml run --rm --entrypoint curl correct -sS -X POST http://formbase:8080/formtypes/items/erasures \
  -H "Authorization: Bearer $SAEM_SOURCE_ERASE_KEY" -H 'Content-Type: application/json' \
  -d '{"documentId": "<the record>", "reason": "removal requested"}'
```

It cannot be undone. The next question is answered without the value; no pass is needed. What stays: that a document was there, when
it was erased and the reason, and **its key** — a group's copy holds the keys of the records it links, so a key that names a person
is not erased by this. Backups, the database's log and whoever already read the value are out of its reach, and the reply says so.

## What this install does not promise

- **A production identity.** The issuer accepts any client and any secret; connect your own, as *Deploying the admin API* in the
  README describes, and serve the admin API over HTTPS.
- **A network between the admin API and the executors.** The admin API asks each executor over plain HTTP on the compose network, with
  `AllowPlainHttp` set for each — the secret travels in the clear there, which is why the install is one machine. Put the executors on
  another host and the admin API refuses an `http` address until it is `https`.
- **One machine, one instance of each host.** Several admin API instances would each confirm under their own lock; the install
  does not share one between them.
- **Keeping the record of who looked where.** The MCP server writes it to its log; the install does not keep that log past
  `down`, and each executor's job history lives in its memory. Send the log to your own pipeline.
- **Services that guard each other on the compose network.** They trust one another there (the source Formbase takes writes
  without a credential); only the admin API, the MCP server and the issuer are published, on the loopback address.
- **A deployment topology** beyond this compose file, **how long data is kept or how it is deleted**, and **how a catalog changes
  between versions** of saem. None of these is designed here.
