# Running the server beside an application

One container — the MCP server — for an application that asks it over HTTP or MCP. Nothing else of saem runs: no store, no executor,
no admin API. It holds no data; every answer is read from the sources when it is asked for. To try all of saem with a sample instead, see
[install.md](install.md).

## What you need

- Docker, and git to build the image. No image is published yet.
- An issuer (an OpenID Connect provider) whose tokens the server will trust, reached over HTTPS.
- A login for each source: for an application read over OData, a client id and secret it gave saem.
- The ontology: a JSON file that declares what is read, and from where.

## 1. Build the image, at a commit you name

```sh
git clone https://github.com/iyulab/saem && cd saem && git checkout <commit>
docker build -f deploy/Dockerfile --target mcp      --build-arg REVISION=$(git rev-parse HEAD) -t saem-mcp .
docker build -f deploy/Dockerfile --target executor --build-arg REVISION=$(git rev-parse HEAD) -t saem-materialize .
```

The second image is used once, in step 3, and need not be installed. What each image is made of, and under which licenses, is in its
`/licenses`. For a machine without a network, `docker save saem-mcp -o saem-mcp.tar` here and `docker load -i saem-mcp.tar` there: that
hands the image on, so read `/licenses` first.

## 2. Declare what is read

`config/ontology.json` says what is read. A first version can be written from what the application says it holds, with `config/sources.json` as in step 3:

```sh
docker run --rm --user "$(id -u)" -v ./config:/config -e SAEM_SOURCE_SECRET_APP saem-materialize \
  draft --sources /config/sources.json --system app --out /config/ontology.json
```

Then make it yours: name the types and fields as people do, leave out what nobody is to ask for, say by which fields a thing is `called`, and add the relations. Look at the
key too: a relation leads to a key, so a table whose rows others name by a code is keyed by that code, not by the row id the source declares.

What it may come to — one application's stock and the alerts on it:

```json
[
  { "kind": "entityType", "name": "Stock", "system": "app", "table": "Stocks", "key": "Code",
    "fields": { "code": "Code", "name": "Name", "onHand": "OnHand", "unit": "Unit" },
    "kinds": { "onHand": "number" }, "called": ["name", "code"], "units": { "onHand": { "field": "unit" } } },
  { "kind": "entityType", "name": "Alert", "system": "app", "table": "Alerts", "key": "Id",
    "fields": { "item": "ItemCode", "severity": "Severity", "needBy": "NeedBy" }, "kinds": { "needBy": "date" } },
  { "kind": "relation", "name": "alert_for", "from": "Alert", "via": "item", "to": "Stock", "inverse": "alerts_of" }
]
```

`system` is the name the settings below use. `table` and the columns are the source's own, spelled as it spells them.

## 3. Check the declarations against the source

Before anything is installed, read the source once as the account will. `config/sources.json`:

```json
{ "app": { "odata": "https://app.example/odata/", "tokenEndpoint": "/oauth/token", "clientId": "saem", "visibleTo": "staff" } }
```

```sh
docker run --rm -v ./config:/config:ro -e SAEM_SOURCE_SECRET_APP saem-materialize \
  check --catalog /config/ontology.json --sources /config/sources.json
```

It names a table or a column that is not there, a key that two rows share, and a relation whose values lead nowhere, and writes nothing.

## 4. Run it

`server.env`, readable by you only — it holds the secret:

```sh
Saem__Ontology=/config/ontology.json
Saem__Identity__Authority=https://issuer.example/realm
Saem__Identity__Audience=saem
Saem__Sources__OData__app__Url=https://app.example/odata/
Saem__Sources__OData__app__TokenEndpoint=/oauth/token
Saem__Sources__OData__app__ClientId=saem
Saem__Sources__OData__app__ClientSecret=…
# One account reads the whole application, so say who may see it whole: a group, service accounts, or both.
Saem__Sources__Declared__app__Group=staff
Saem__Sources__Declared__app__Accounts__0=nightly-report
# A line for every request in and out is not worth keeping; the record of who looked where is logged apart and stays.
Logging__LogLevel__Microsoft.AspNetCore=Warning
Logging__LogLevel__System.Net.Http.HttpClient=Warning
```

```sh
docker run -d --name saem --init --restart unless-stopped --read-only --tmpfs /tmp \
  --env-file server.env -v ./config:/config:ro -p 127.0.0.1:8080:8080 saem-mcp
```

The server speaks plain HTTP: it is for the application on the same machine or network, and a proxy with a certificate goes in front of it
anywhere else, since every request carries a token.

**It does not start with settings it could not serve.** A source declared to no one, an issuer that is not on HTTPS, a store without an
address, or a name that is no setting stops it, and the last line of `docker logs saem` says which. What can be put right while it runs is a
warning instead: an ontology that cannot be read, or a system in it that no source is configured for.
(The warnings about data protection keys can be passed over: the server encrypts nothing with them.)

## 5. See that it answers

```sh
curl -i http://127.0.0.1:8080/health     # 200: the server is up. It says nothing of the sources
curl -s http://127.0.0.1:8080/records -H "Authorization: Bearer $TOKEN" -d '{"type":"Stock","read":["name","onHand","unit"]}'
```

The listing is whole when its last line is `"kind":"end"`, and it is every record the application holds when its first line names `visibleTo`.
**An empty listing without `visibleTo` means this token is not one the source is declared to**: look at the token's `sub` and `groups`.
What the calls and the answers look like is in the [README](../README.md#mcp-server).

## Afterwards

- **The ontology** is read again on every call: replace the file and the next call uses it; while it cannot be read, calls are answered `503`. Mount the directory, as above, not the file — an editor
  that replaces a file leaves the container with the old one.
- **Settings and secrets** are read at start: `docker rm -f saem`, then step 4 again. Nothing is lost; the server keeps nothing.
- **An upgrade** is the same with a new image. Keep the old image until the new one has answered step 5, and go back to it the same way.
- **Who asked for what** is in `docker logs saem`, one line a call (`Saem.Mcp.InteractionLog`). Docker keeps it only as long as the container:
  send it to wherever your records are kept.
