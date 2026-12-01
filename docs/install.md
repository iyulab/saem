# Installing saem on one machine

This installs saem — the MCP server, the administration console, one executor for each of two groups — beside a small forms
source (MorphDB and Formbase) and a development issuer, with a sample to try them on. Everything is built from this source tree.

**It is for evaluation.** The development issuer mints a token for anyone who asks, and the console is served over plain HTTP on the
machine's loopback address. Read *What this install does not promise* before putting it anywhere else.

## What you need

Docker with Compose v2, and git. Nothing else is installed on the machine: the hosts are built in containers. The first start
downloads base images and builds the console's screens, so it needs the network and takes a few minutes.

## Install

```sh
git clone https://github.com/iyulab/saem && cd saem
sh deploy/install.sh                                          # writes deploy/.env with generated secrets
docker compose -f deploy/compose.yaml up -d --build --wait    # every service reports healthy
```

`deploy/.env` holds the ports and every secret, generated on the spot; keep it private. `install.sh` refuses to overwrite it.

Then open <http://localhost:58081> and press **Sign in**: you are signed in as `pat`, a builder in the group `g-plant`. Overview
says *Nothing is declared yet* — the sample catalog waits as a draft, which *Try the sample* confirms.

## Sign in

Signing in sends you to the development issuer at `http://issuer.localhost:58080` and back. Your browser reads `*.localhost` as this machine; if yours does not,
add `127.0.0.1 issuer.localhost` to your hosts file. Change the ports in `deploy/.env` before the first start if they are taken.

## Try the sample

The install files twenty-two documents into the forms source (items, work orders and readings, filed by `alice`, `bob`, `olive`,
`pat` and `nobody`) and leaves a sample catalog waiting as a draft. Some rows carry a `CANARY` value: a mark that must reach no one
who may not read its row. The readings are `pat`'s and hard to carry: an exact whole number past 2^53, an offset time, a decimal and a
date the table cannot hold (an answer lists them as unread, never as empty), a key with spaces, and a key that two rows share (the
copy keeps no edge for it, and a pass that skips it ends with exit code 3 and still succeeds).

1. In the console, open **Draft** and press **Confirm the draft**: that puts the sample catalog in force.
2. Open **Groups** and, for `g-plant` and for `g-office`, press **Refresh from the source**. Each group reads the source through an
   account of its own and keeps its edges in a store of its own. The console asks once more before it reads everything: press **Run it**.
3. Run the check; it asks the questions the sample's answers are known for, as the people the sample names:

   ```sh
   docker compose -f deploy/compose.yaml run --rm check
   ```

   It ends with `check: all pass`. `--change` also corrects and retires a filed row and checks the changed-rows pass against a
   whole one; it changes the sample, so run it once and last.

4. To see a correction travel, file one in the source and read it back:

   ```sh
   docker compose -f deploy/compose.yaml run --rm correct   # work order WO-2701 now points at item I-500
   ```

   then, in **Groups**, press **Only what changed** for both groups and **Verify the copy**: each copy matches the source. This
   changes the sample, whose answers the check knows as filed — so run the check before it, not after.

To ask the MCP server yourself, take a token for a person from the issuer — `POST http://issuer.localhost:58080/rig/token` with
`grant_type=client_credentials`, `client_id=<person>`, `client_secret=<any non-empty value; this issuer does not check it>`,
`audience=saem`, `scope=saem-rig` — and call the `lookup` tool at `http://localhost:58082/mcp`.

## Connect a model (optional)

The sample works without one. To draft an ontology from the filed forms, add three lines to `deploy/.env`:

```
SAEM_MODEL_ENDPOINT=https://your-model-host/v1/
SAEM_MODEL=your-model-name
SAEM_MODEL_API_KEY=...
```

and run `docker compose -f deploy/compose.yaml run --rm author`. A model that thinks takes minutes — a few for the sample; the run says that it is still waiting every half minute, so a quiet terminal is not a stopped one. Up to 20 documents of each form type are sent to that endpoint,
and to nothing else. The draft it writes replaces the sample draft and waits for a person to confirm it in the console. The model drafts only what the catalog in force does not declare yet: run it before confirming the sample, or it has little to add.

## Stop, start, remove

```sh
docker compose -f deploy/compose.yaml stop            # keeps the data; `up -d --wait` starts it again
docker compose -f deploy/compose.yaml down -v         # removes the containers, the networks and every volume
docker compose -f deploy/compose.yaml --profile author --profile check --profile correct down -v --rmi all
                                                      # the same, and every image this install built or pulled
rm deploy/.env                                        # then `sh deploy/install.sh` makes a new install
```

## Replace a secret

Each group's executor accepts the secret the console presents to it. To replace `g-plant`'s, put a new value in `deploy/.env` as
`SAEM_G_PLANT_EXECUTOR_SECRET` (24 or more characters; for example `od -An -tx1 -N24 /dev/urandom | tr -d ' \n'`) and run
`docker compose -f deploy/compose.yaml up -d executor-g-plant console`. The old value is then refused by the executor. This is the secret the install enforces: the development issuer does not check the console's client secrets, so replacing those protects nothing.

## What this install does not promise

- **A production identity.** The issuer accepts any client and any secret; connect your own, as *Deploying the console* in the
  README describes, and serve the console over HTTPS.
- **A network between the console and the executors.** The console asks each executor over plain HTTP on the compose network, with
  `AllowPlainHttp` set for each — the secret travels in the clear there, which is why the install is one machine. Put the executors on
  another host and the console refuses an `http` address until it is `https`.
- **One machine, one instance of each host.** Several instances need a shared key ring for the console's sessions and affinity
  or a refresh-token reuse window at the issuer (see the README).
- **Keeping the record of who looked where.** The MCP server writes it to its log; the install does not keep that log past
  `down`, and each executor's job history lives in its memory. Send the log to your own pipeline.
- **Services that guard each other on the compose network.** They trust one another there (the source Formbase takes writes
  without a credential); only the console, the MCP server and the issuer are published, on the loopback address.
- **A deployment topology** beyond this compose file, **how long data is kept or how it is deleted**, and **how a catalog changes
  between versions** of saem. None of these is designed here.
