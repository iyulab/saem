# saem

**Saem** — Korean for a natural spring: scattered streams seep in, gather, and rise again
as a wellspring of knowledge

> An on-premises context layer for AI that acts on someone's behalf. It sits read-only on top of
> an organization's existing line-of-business systems, connects their scattered data into a single
> ontology, and serves grounded facts from it — to agents and to the applications built on it. It
> draws no screens of its own. It is designed so that every query runs as the person being acted for —
> or, at a source that cannot tell people apart, only for the group declared to see it whole — and every
> fact it returns carries its source.

**Status: early implementation — nothing is published.** What runs: connectors that read
PostgreSQL, MySQL, MorphDB, Formbase and SQLite sources, and copies of other systems served over HTTP; an authoring pass (`saem-author`) that drafts the
ontology's declarations from Eyu's proposals for a person to review; a lookup walk that reads each hop
through a session opened as the person it is for; an MCP server whose one lookup tool runs as the
person a request's bearer token names, and beside it, for applications, the same lookup over plain HTTP and a listing of one type's records; and a materialization pass (`saem-materialize`) that keeps
each group's relation edges and identities in that group's own store, whole or only where rows changed
(all below). A MorphDB source, and a MySQL source whose server accepts OpenID Connect logins, is read with
the person's own token, exchanged for one meant for it; a PostgreSQL source still logs in with a
password per person, until its driver can present a token. All of it runs on synthetic fixtures,
not yet on a real organization's systems — so much of this README, the permission principle
included, still describes what saem is meant to be rather than what it has shown. The architecture
and ADRs are still under active revalidation. What comes next is under [Roadmap](#roadmap).

---

## The problem

Business knowledge lives across several line-of-business systems (ERP, MES, CMMS, and others),
and each system is complete only within itself. Questions answerable inside one system are
already solved. The ones that are not are the questions that **cross system boundaries**.

**The same gap, with a different reader.** More and more of what reads these systems is not a
person but an AI acting for one — an agent, or an application someone generated for their own
work. Such a reader needs what a person needs, and one thing more: it must see **only what the
person it acts for may see**. A copy of the source's access rules evaluated in some other store,
or one service account shared by everyone, stops being acceptable once the reader is a delegate.
(saem's own answer to this has a documented residual at the edge level — see *Principles*.)

How that gap is handled today, and where each approach breaks:

| Current approach | Where it breaks |
|---|---|
| People walk between systems and assemble the answer by hand | Cost scales with human time, and the result is never reused |
| BI and reporting dashboards | Only show the axes someone chose in advance; a new question means a new development request |
| Vector RAG chatbots | Get relational and structural questions (multi-hop, cross-system) **plausibly wrong**, and cannot show the path that produced the answer |

The third one is where saem sits — and that position is two separate statements.

**Why it exists.** saem is built not to make up what the sources do not hold, to answer within
the permissions of the person asking, and to name the source of every answer. When it cannot
ground an answer, the result is an **error** rather than a plausible wrong answer. Refusing to
answer without grounding is how that gets enforced; give it up and saem is an expensive RAG.
It does not claim that an ontology by itself makes a model more accurate: a model given the same
knowledge in another form may answer just as well.

**What is still empty.** Sitting read-only on top of existing line-of-business systems,
attaching grounding to every answer, and respecting source-system permissions — we have not
found a product that does all three. **That is an empty seat, not a proven advantage**: of the
three, the permission axis is the one still open at the original source systems.

> *Re-checked 2026-08-24: newly released control-plane, agent-building, and MCP-integration
> features from several graph database and ontology-platform vendors were reviewed against this
> claim, across two passes. None of them alter it — the tools reviewed operate on data already
> loaded into their own managed store, with access scoped to that store's own accounts, rather
> than live, per-end-user delegated queries back to the original source systems that enforce
> that system's own row- and field-level permissions. This remains an observation to re-verify
> periodically, not a permanent fact.*
>
> *Re-checked 2026-09-06: three further 2026 entrants — a cloud data platform's cross-source
> shortcut feature, an enterprise search assistant, and an ontology platform's MCP endpoint — each
> evaluate access against their own store or a mirrored copy of the source's ACL (a configured
> connection credential, an ACL mirrored at crawl time and evaluated at query time, the platform's
> internal permissions). None runs the query back to the source system as the end user. The seat
> is still empty. One thing the same review did establish: pass-through session credentials,
> constrained delegation and on-behalf-of flows are standard features of established data
> virtualization products, so the delegation this project assumes is an adoption, not an
> invention — with a documented cost, one connection pool per user, that the assumptions above
> now carry.*
>
> *Re-checked 2026-10-26: one ontology platform's documentation now states that authoring and
> querying respect the user's access to the bound data, including row-, object- and column-level
> security enforced at the source, and that queries run against the live bound source rather than
> a copy held in the ontology. Its bindable sources are items of the same platform; an outside
> system takes part as a mirrored copy, so what is enforced is the platform's own rendering of the
> source's permissions, not the source system's. Whether grounding is attached to every answer was
> not established. The permission axis is therefore no longer unsolved in general — it is solved
> inside one platform's boundary — and the seat, read-only queries back to the original system under
> that system's own permissions, is still empty. **Re-check by 2027-01-26.** A claim about who else
> is in the market is true on the day it is made and quietly stops being true afterwards; the date
> says when this one has to be looked at again rather than leaving "periodically" to whoever
> remembers.*

## Principles

The boundaries below, and those under [What saem is not](#what-saem-is-not), are also stated as
numbered clauses with an amendment procedure in [docs/CONSTITUTION.md](docs/CONSTITUTION.md).

**saem does not reimplement authorization — but it enforces it at two points.**
This one comes first because it is a boundary rather than a trade-off: the principles after it
are weighed against each other, and explainability is the first priority *inside* this line, not
a reason to cross it. It is also the principle furthest from being implemented (see the status
note at the top).
What is materialized never passes through query-time federation, so delegating to the source
system at query time alone would leave the relationship graph outside the permission model.

| Point | Covers | How |
|---|---|---|
| Materialization | Graph, indexes, embeddings | Materialized per group profile; instance edges inherit source-record visibility |
| Query | Record bodies | Federated with the credentials of the person asking — or the person an AI is asking for; row- and field-level rules are enforced by the source system. A source that cannot tell people apart is read only for the one group declared to see it whole |

**Edges by group, bodies by user.** A documented residual: within a group, differences between
individuals are not reflected in edge visibility — group partitioning narrows that exposure but
does not eliminate it.

**Explainability is non-negotiable, and it is enforced by the contract — not by a prompt.**
A response is a structure of `{claim, sources[], paths[]}`, and **a claim with no sources cannot be
expressed at all**. A fact is stated once: when the walk reaches it by several ways, the claim carries each way in `paths[]`. Natural language is a rendering of that structure. When a query returns
nothing, saem refuses without invoking the model. If a principle is non-negotiable, the format
must not be able to express a violation. This costs real coverage, real latency, and — deliberately —
**synthesis**: "defects on this line are trending up" is a claim that lives in no single record.
Where the consumer is itself a synthesizer — an agent — that cost becomes a division of labour:
saem vouches for the facts and the path to them; conclusions drawn across them are the
consumer's, and saem's contract does not extend to them.
(*Grounding* here is that citation — an answer traceable to the source records it was read from.
It is not what LLM-based biomedical extractors call *ontology-based grounding*, the normalization
of a mention to a reference-ontology term id; saem does no such lookup, and "grounded" in these
documents always means "traceable to records".)

**saem never writes to source systems.** It is read-only. When something must be recorded, it goes
into saem's own space, and that space is bounded by a **reducibility rule**: every ontology
instance node must reduce to at least one source record. Nodes that unify entities across systems
are references to several records, and concepts that exist only in the organization (a line, an
equipment group, a crew) may exist only as **groupings** — they carry no facts of their own, and
their grounding is their members. This is the data-model form of the same principle: no
ungrounded answers, no ungrounded nodes.

**What grows is models, not code.** Connectivity is limited to a small set of generic primitives.
Growth happens through ontology assets — domain packs and mapping templates.

## How it works

**Hybrid data ownership, in three layers.** saem materializes ontology structure and
relationships; record bodies are federated at query time and are never materialized. Ownership of
the original data stays with the source system. What is materialized is partitioned by visibility:

| Layer | Visibility |
|---|---|
| Type and relationship **schema** | Organization-wide |
| **Instance edges** | Inherit the source record's visibility |
| Indexes, graphs, **embeddings** | Built only within what the channel's scope permits |

Embeddings are the sharpest edge: they are derived from record content, so content crosses the
boundary at materialization time — before anyone asks a question.

**Build pipeline.**

```
  saem-agent                channel                   the consuming application
  ──────────                ───────                   ────────────────────────
  knowledge scoping    →    access assignment    →    its own chat, widgets and screens,
  (optional)                users / groups            calling the contract
  API-only                  (also the materialization
                             partition key)
```

The contract is the first-class output. A **`saem-agent` is a contract, not a runtime** — saem does
not build an agent loop. What that contract carries is the distinguishing part: a knowledge scope,
the grounding a claim must cite, and the authority the query runs under. **How it is delivered is
not** — saem owns an MCP **server**, but exposing an ontology over MCP is table stakes as of 2026
(see the re-check above: every recent entrant does it). Read the protocol as the transport it is,
not as the reason to choose this. saem builds no chat, widget or screen on it: every application —
a chat, an embedded widget, a builder's workbench — reaches saem over the same contract and admin
API, so nothing of saem's own reads around them. The reference for the contract is its
documentation, skills and contract tests, not a built-in interface.

**The answer contract** (`Saem.Contracts`, no reference to the server) is what a consumer codes
against. A lookup starts at one entity, follows declared relations, and reads declared fields — the
caller composes it in the ontology's terms; no model sits inside saem's path. The start names its
entity by its key, or by a declared field and the value it holds. The answer is either facts, each
with the source records it was read from and the relations that reached it, or a refusal that says
where the walk stopped — or, when the start's value is held by several entities the person can see,
those entities (`candidates`: each key and the record it was read from) to start again from by key. A fact without a source cannot be built.
An answer may also list fields it read and does not state (`unread`: the entity, the field, a `reason` and the source records a claim would
have cited): with `skippedAtProjection`, the form document holds a value its projection could not put in the table, so the empty column is not
stated as an empty field — read the document. An entity whose every asked field is one of these is still answered, with no claim, not refused. A refusal never
says "does not exist" where that is not known: a source that enforces its own permissions returns no rows both for what is
absent and for what this person may not see, and saem cannot tell the two apart. Where it can — the person is one of the
group a source is declared visible to whole (below) — the refusal names that group (`visibleTo`) and says there are no such rows. An answer is not a
snapshot: each source record says when it was read (`readAt`) and, where it was read from a collected copy,
up to when that copy is current (`asOf`), and a walk that crosses systems reads
them one after another. Every answer names the version of the ontology it was walked in
(`catalogVersion`), and `ContractSchema` gives the same shape as a JSON Schema — it holds the rules
the constructors hold, so a consumer validating against it refuses what the contract cannot build.
Where a table is a projection of documents kept elsewhere — a form's records, projected by Formbase —
and that projection is behind its documents or left some of them out, a source read from it says so
(`projection`: `stale`, `unverified`, `notProjected`, or `incomplete` — a current projection that could
not map some documents, which are then in no row, or some values, which are then in no column), and so
does a refusal at it: the value is what the table holds, and the documents may say more. The server asks
the Formbase that projects the table (`Saem:Sources:Projections:<system>`: its URL, and the form type
each table is projected from; a table of such a system that names no form type is warned about at start) once per table per lookup, over the deployment's own key, since the state
is about the form type and not about anyone's rows — and what the projection skipped: at once for a
current projection, and for one behind its documents only when the lookup read an empty column. The
list of skipped values names documents, so it is matched against the records this person read (by the
document id the type's `record` columns cite, and the column) and is never returned; a type that cites
no document, or a deployment that names no Formbase for the table, states an empty column as empty. A
Formbase that cannot answer leaves it unsaid.

**The ontology a lookup walks** (`Saem.Ontology`) is a set of declarations: each entity type
stands on one table of one source system, with its key column, its fields and — where a row is
cited by something other than its key — the columns that name the record it is, and each relation
leads from a field of one type to the key of another. A relation between two systems is not a
foreign key — neither source holds it — so it exists only as a declaration. A type may say what kind
of value its key is (`keyKind`: `text`, the default, or `number`) and what kind each field holds
(`kinds`: `text`, `freeText`, `number`, `date`, `key`). A number key is compared as the integer it
spells wherever keys meet — a lookup's start, a field followed to the next entity, a relation walked
backwards, the edges built for groups — so a reference written `0007` reaches the entity keyed `7`.

Where no one column names a row and several together do — an order's number and the line on it — the type's
`key` is the list of them (`"key": ["order_no", "line_no"]`), and a relation that leads to it says which of its
own fields hold them, in the same order (`"via": ["order_no", "line_no"]`). `keyKind` is then one kind for every
column or a list with one for each. The order the declaration gives is the order everywhere: a lookup's start
gives the key as an array of strings in it (`["SO-1", "10"]`), and an answer's `entity.key` is that array — a type
one column keys still answers with a string. A row with one of those columns empty names no such entity, and a
reference with one of its fields empty leads nowhere: the lookup stops there and says which field. A relation that
gives another number of fields than the key has columns is refused when the declarations are read. Adding, dropping
or reordering the columns of a key is a breaking change, since every key written down before it reads otherwise.

A type may also say which of its fields people call its entities by (`called`: a product's name, an order's
number — text, in the order they are to be shown): a lookup then starts from part of a name (below), and
candidates are shown by it. A type and a relation may each say what people call it (`label`) and what it is in one
line (`description`), and a type the same of its fields (`fieldLabels`, `fieldDescriptions`, by field name): the
declared names stay what a call uses, and these are what a person's question is matched to and what an application that
reads the catalog shows. An answer carries a field's label beside its name (`fieldLabel`), so an application shows the
person's word without reading the catalog. They are optional, change no fact, and are never a breaking change. A type may
say what the codes a field holds stand for (`codes`: `{ "state": { "D": "in production" } }`): the claim keeps the
code, which is the source's fact, and carries the words beside it as `meaning`. And it may say what a number is
counted in (`units`), wherever that is said — always the same (`{ "is": "kg" }`), by a field of the same record
(`{ "field": "unit" }`), or by the record a relation leads to (`{ "through": "received_for", "field": "unit" }`: what
was received is counted in what it was ordered in). The claim then carries `unit`, with the record it was read from,
read as the person like any other; where it was to be read and was not found, `unit.value` is null — the number has a
unit that is not known, which is not the same as having none. A relation may say that what it leaves is a `part` of
what it leads to — a line of its order, not a mention of it — and which field puts the parts in `order`: a walk
backwards then answers them in that order. The tool's description says all of these where a caller learns the vocabulary. A
claim carries its field's declared kind (`fieldKind`), and the tool's description lists the kinds: a
`freeText` value is whatever a person typed, so a consumer can hold it apart from instructions. A lookup is checked
against the declarations before any source is asked: a type, relation or field the ontology does
not declare is a malformed question, answered as an error rather than as a refusal. A key that the
source answers with more than one row is an error of its own too: the ontology declares the column as
the type's key and the data says otherwise, so nothing is stated — said as that mismatch, naming the
type and its key column and never the key, not as a source that failed and not as a refusal (the
interaction log records it as `invalid` with the error type `ambiguous_key`). A start's `key`
and a `where`'s `value` are written as strings whatever the field holds, and a value or a start key the
source refuses as one its column cannot hold is an error about the arguments naming the field or the key,
rather than a source that failed: a MorphDB source says so for text where the column is a number, and a
MySQL source for text that is no date in a `date`, `datetime` or `timestamp` column. Where a source does
not refuse such a value — a PostgreSQL source, and a MySQL numeric column — it names no row. A key the
walk took from a row is the data's, and a source that refuses it has failed. The
declarations are read behind a catalog port; the first adapter reads a JSON file and is re-read on
every lookup. The walk itself (`Saem.Query`) reads one source row at a time through sessions opened
as the person the lookup is for, follows each relation by the value it read, and builds the answer
from those reads alone — where a read returns nothing, the lookup is refused at that hop, naming the
relation and the system.

A lookup starts from a `key`, from the exact value of a field (`where`), or from what a person calls the entity
(`called`): words that stand together, letter case aside, in one of the fields its type is `called` by. One
entity answering is walked from, and the answer's `startedAt` gives its key and its name in full, since only part
of it was asked with. Several are `candidates`, each with the fields that tell it from the others — what it is called
and, when the path is empty, the fields the lookup asked to read — from the same read that found them, so a caller
can pick without asking again for each. The source does the looking and reads nothing in the words as a pattern
(PostgreSQL, MySQL, SQLite, MorphDB and OData sources can; a collected copy only compares whole values, which
`saem-materialize check` notes as `unsearched` and a lookup says). SQLite sets letter case aside for ASCII letters only.
Where nothing the person may see carries the words, the refusal names the fields they were looked for in (`soughtIn`) and
says how: a name spaced or ordered differently does not match. A `key` is compared as the source holds it,
letter case included: where people type a number in either case, declare its field in `called` and start by that.

A record the person did read may name no next entity: the field a relation is followed by is empty. That is a
fact of the record, not a source's silence, so it is said apart. Where no way of the walk leads on, the refusal is
`nothingToFollow`, and no source is asked for a next entity; where some do, the answer is theirs. Either way
`stopped` names each entity the walk ended at, the field, and the record that was read — with `unread` where the
field is empty only because a projection could not put the document's value there.

A lookup that fails is neither: the tool result is an error, its text names the source system that failed or was
being waited for at the deadline and the step it was asked at (`atHop`), and `_meta` says the same under
`saem/failure` (`kind`: `source`, `deadline`, `materializedRelations` or `internal`, with `system` and `atHop`
where a source was being asked). The system is the ontology's name for it; hosts and a server's own words stay in the log.

Two more kinds of declaration name nodes no single row is. An `identity` says when an entity of one
type and an entity of another (or of the same type, for duplicates within one table) are one thing —
by fields that must hold the same value (`match`) or by a named linkage rule (`linkage`), never both —
and who settles a pair it finds (`decision`: `automatic`, or `confirmed` by a person). A `grouping` — a
line, a fleet, a team — is nothing but its members: each member type names the field whose value is
its group's key (`members`), and the declaration has no fields of its own; a file that gives a grouping
one is refused, since a fact about a group is one a source must hold — as is any member a declaration does not read
(`tabel` for `table`): the file is refused and the member named, rather than the typo being dropped. Both stand only on declared types
and fields, and neither matches on a `freeText` field or a date against a value of another kind. They
are declared, checked and part of the ontology's version. A materialization pass (below) finds what each
identity declaring a `match` says is one thing — the entities whose matched fields hold the same values,
read as the group — and files it in the group's store beside the edges: a canonical id per thing, issued
once and carried from pass to pass (a merge keeps the older id, the part split off gets a new one), a
cross-reference per member, and the grounds each pair was judged on (the rule, its score, the two entity
IRIs, who judged, the pass) — no value of any record. A thing the pass does not find again, none of whose
members it read at all (its sources read while they were short), keeps its id through that pass, marked, and
the pass says `N not found and kept until the next pass`; the next pass retires it if it still reads none of
its members, and finds it under the same id if they are back. A thing whose members were read and no longer
match goes at once. A person's judgment of a pair wins over the rule run
again: `saem-materialize judge --group <name> --base-iri <iri> --identity <name> --first <iri> --second <iri>
--same|--different --by <id>` files it in the group's store as a ground of its own (an opaque person id, never a name; the two IRIs
must be entities of the identity's types under the group's base IRI, or the judgment is refused), and the
next pass takes it — a pair judged the same is one thing whatever the rule says, a pair judged different
leaves the rule's thing, both of them. An identity a person settles (`confirmed`) has the rule's pairs as
candidates only: a thing is issued an id once a person has judged a pair the same.

A judgment settles a pair; an answer does not. Asked whether two entities are one thing, a person may say they are
the same, that they differ, or that they cannot tell, and what each person said is kept in the group's store, one answer
to a person and pair, beside the pair until someone judges it (the executor's `answer` job, below). No answer, however many agree, changes
what the store holds to be one thing.

People are asked one pair at a time, through the admin API (*Admin API*, below), of the identities a person settles. What
a question was drawn from and how likely it was to be drawn are kept with it before it is shown, because what the answers say about the rule can only be
read by how the pairs came to be asked: seven in ten are pairs the rule could not decide, two in ten pairs it scored a match — asked only
the first, people never see what the rule is sure of and wrong about — and the rest are pairs a person has judged and
pairs the same person answered over a week ago. A kind with no pair to give leaves its share to the others, and the question says so.
Two things this cannot find: a pair the rule scored as two is not kept, so nobody is asked about it; and an identity the
rule settles is not asked about, since a lookup already shows its answer.

An identity by a `linkage` rule scores pairs instead of requiring equal values. The rule is a declaration
of its own — the pairs of fields compared, each by a method (`exact`, `jaroWinkler`, `tokenJaccard`,
`mongeElkan`) and the similarities at which its values agree, and optional match and non-match
thresholds — and is part of the ontology's version. `saem-materialize fit --identity <name>` fits the
rule's agreement rates (Fellegi–Sunter) to everything the group's account reads and keeps them in the
group's store — rates only, no record value; every pass scores with that fit, so a pair scores the same
from pass to pass, and leaves the identity out, saying so, while no fit is kept or the rule has changed
since. Between two types, two rows of one type are never paired. A rule-settled identity's things are what
its match pairs join, and a pass says how many pairs it left undecided between the thresholds; for one a person settles, every pair scored a match or undecided is a candidate for
that person. Every pair of the two types is compared, and the pass says how many; past twenty million pairs a
fit or a pass compares none and says why. For types that large the rule declares `blocks` — alternatives,
each a set of its compared field pairs — and only the pairs that hold the same values on every field of one block are scored:

```json
"blocks": [ [ { "first": "bizNo", "second": "regNo" } ], [ { "first": "name", "second": "name" }, { "first": "city", "second": "town" } ] ]
```

What the blocks do not reach is never scored, and nothing can say it was missed: a true pair whose number and name were both
typed differently stays two things in silence. So use at least two blocks that would not fail together. Two also let the
fit see each field — how often one thing's records agree on a field is fitted on the pairs of a block that does not name it, and how often two
things' do on pairs drawn from all, so choosing pairs that agree does not make agreement look common. The fit names any field it had to assume.
The groups a lookup can start from are not built yet.

A path crosses an identity by its name, from either of its types to the other (or to the same type, for
duplicates): the step asks the identities filed for the person's groups which entities are one thing with
the one reached, then reads each as the person — the same way a relation is walked backwards (below),
bounded the same, its partitions reported the same. Only a pair the identity settles as one is crossed: by
its rule where it is `automatic` and no person said otherwise, by a person where it is `confirmed`. The hop
names the identity and says who settled the pair (`identity`: `automatic` or `confirmed`), and nothing of
the grounds. An identity's name is a step's name, so it may not be a relation's or an inverse's.

A relation may also declare an `inverse` — its name walked backwards, from an entity to every entity
that leads to it (`owl:inverseOf`). For a person in no group the deployment keeps edges for, the source is asked
directly, as that person, for the rows whose field names the entity: one read per entity reached, bounded like any
step, of the source as it is now. Each such read compares one column over a whole table, so a deployment whose
tables are large and not indexed by it builds the edges ahead of time instead. For a person in such a group a backward
step — anywhere in a path — asks the edges materialized for the person's groups (below) which
entities lead there, then reads each of them as the person and keeps only the ones the source shows and
still says lead there: the edges find candidates, the answer is still the person's own reads. Each
group's partition is answered on its own and the hop names it. Two steps only a partition answers: crossing an
identity, and walking back to a type whose key is a `number` through a column the source does not say holds integers —
it is compared as text, so a row that spells the number otherwise would be missed (PostgreSQL, MySQL and OData sources
say it by the column's type). There a person in no group the deployment keeps
edges for is refused for that reason (`noMaterializedPartition`), and no source is read. A person whose groups keep edges, but
none of whose copies holds one leading to the entity, is refused with `noMaterializedEdge` — also with no source read, and saying so:
a copy that has not been refreshed yet cannot be told from one with nothing to say, and neither is the source's silence
(`noVisibleResult`, which is only for what a source was asked and did not show).

Each partition such a step read is reported on the answer (`partitions`), with what it says beyond the
facts. `blocked`: the partition led to entities the person's own reads did not show — they changed since
the edges were built, or the person may not see them; saem cannot tell which, and says nothing of what or
how many. A refusal can carry it too, and then both hold: no row was visible, and the group knew of
something. `incomplete`: the partition was built without some of its source documents, so entities may be
missing — it is read over the edges that stand, since an edge only finds a candidate and a missing one can
leave an answer out but never put a wrong one in. A step is bounded: when a partition leads to more
candidates than one step may read (`Saem:Lookup:MaxCandidatesPerStep`, 50 by default), none is read and
the lookup is a tool error asking for a narrower one — a limit of saem's, not an answer about the sources.
The same limit bounds a start named by a value.

**Ontology authoring** combines standard domain packs, entity/relation proposals from
[Eyu](https://github.com/iyulab/Eyu) (the LLM-assisted extraction and mapping engine, consumed —
not built here), and human review. Changes flow as changesets through simulate → apply → rollback.
The first step of that path is `Saem.Authoring`: Eyu speaks of entities — this record is a supplier,
that work order names this item — and the ontology speaks of types, so `DeclarationDrafter` reads
the declarations off the records a proposal cites. A type stands on the table of the subject whose
records denote its entities, keyed by that subject's key field; a relation leaves its type through
the field that, in every proposed instance, holds the key of the entity it leads to. A type keyed by several columns
is declared by a person, and so is a relation to one: the draft says so in a note. Declarations
already in force are never changed, and anything the proposal said that cannot be declared — a type
only mentioned, a relation two fields could carry — comes back as a note naming its records. The
draft is written in the catalog file's own form, existing declarations first, so the review is a
diff a person accepts or trims before the file is replaced. `DeclarationAuthoring` runs one such
pass end to end: it samples each subject through a connector, hands Eyu the types already declared
as names in use — so a kind the ontology has is proposed under its name, not a new one — and
returns the draft with the proposal and the records it cites. A type is its table, not its name: a
proposed type on a table a declared type already stands on is read as that type, whatever the proposal
called it. `AuthoringPass.ToReview()` writes the pass as a person reviews it — each added declaration
with the records it was drawn from, what could not be declared and why, what Eyu left out, and the
file that would replace the catalog. A subject's key is the caller's word, and the sample can show
otherwise: where sampled records of a subject share a key value, the type is still drafted and the review
says so beside it and at its head — how many of the sampled records share a key value, in counts and with no
value its evidence does not already show. It is a note for the person deciding, drawn from the sample alone;
`saem-materialize check` is what reads the whole table.

`saem-author` (`src/Saem.Authoring.Cli`) runs that pass from a terminal, for an administrator: the
documents are read from a Formbase instance, the declarations in force from the catalog file, and
the subjects from a sources file that says where each one's rows stand for a lookup. Out come three
files, a review, a draft catalog and the pass's proposals; nothing else is written, and an existing file
is replaced only with `--overwrite`; the catalog in force is never the draft's destination unless
`--replace-catalog` says so too (a draft written over it is in force before anyone has reviewed it). A subject is sampled from the most recent end of its stream by
default, so a form revised since it was first filled in is read as it stands now; `--sample oldest`
reads from the start instead.

**What the pass reads, sends and writes.** Authoring is an administrator's act, not a person's lookup: the pass reads the
sampled records with the administrator's own Formbase key (`SAEM_FORMBASE_TOKEN`), whatever any one person may see,
sends those records to the model endpoint you name, and the review file carries them too (the records each declaration was
drawn from; the proposals file holds the declarations and what the pass was made with, not the records). Choose the model endpoint as you would choose where the records themselves may be stored, keep
the files where only the administrator reads them, and do not commit them to a repository others read.

```sh
# sources.json: { "items": { "system": "forms", "table": "items", "keyField": "item_code", "record": ["fb_doc_id"] } }
SAEM_MODEL_API_KEY=… saem-author --formbase http://localhost:8080 --sources sources.json \
  --catalog ontology.json --model-endpoint https://models.example/v1 --model <name> --model-stream \
  --draft ontology.json --overwrite --replace-catalog   # catalog under version control: the review is then `git diff ontology.json` + review.md
# without --replace-catalog the draft goes to its own file (default draft.json) and the catalog is untouched until a person adopts it
```

The pass also keeps what it proposed (`--proposals`, default `proposals.json`), since the review edits the
draft. Once the review is in the catalog, `saem-author settle --proposals proposals.json --catalog
ontology.json --records settled.jsonl` adds one line per proposal to a file of settled records in the
form [Gil](https://github.com/iyulab/gil/blob/main/docs/settled-records.md) reads: whether the
declaration was taken, and as proposed or changed (`AcceptOther` · `CorrectOther` — the suggestion came
from the pass, not from Gil), with the pass as its batch. The records are kept before anything reads them:
how often proposals of each kind are taken as they were is what a calibrated promise about them would be
chosen from. A pass is recorded once; `--settled-by` keeps an opaque reviewer id, never a name. The lines
carry what was suggested, which Gil reads from its 0.27.0 (Rust `iyulab-gil` 0.9.0) on.

Before a changed catalog goes in force, `saem-author diff --before ontology.json --after draft.json`
sorts the change mechanically: **breaking** — a type, relation, field, inverse, identity or grouping
member taken away, or one that now reads another table, column or key, compares its keys otherwise,
cites its records otherwise or tells what is one thing otherwise, so a call that worked may now be
refused or answer from somewhere else — and **additive**, everything new. A declaration renamed reads as
one removed and one added. Each line names the declaration and the change, the breaking ones first,
under the two catalog versions an answer carries; the exit status is 1 when any change breaks.

`saem-author shadow --proposals proposals.json --formbase http://localhost:8080` looks again, in Formbase,
at the documents a pass drew its proposals from — each entity type's and relation's, read back from the
form type's stream: still the current version of its record, corrected since, retired, or gone, and whether
the field the proposal depends on is carried. No model is asked. What it finds is appended to
`shadow-judgments.jsonl` beside the proposals; nothing that authors, reviews or settles reads that file,
so deleting it leaves everything else as it was. A fresh pass is nearly always found whole — the check is
for what moves in Formbase between the sample and the review, and run again later it appends again. It
says the line from a proposal to its records still holds, not that the records bear out what the proposal
says.

With `--repeat-consistency` (and `--model-endpoint`, `--model`, optionally `--repeats`, default 5) the same command also
asks a model, one repeat after another, whether the records it just read support each proposal, and keeps
what every repeat said: all alike is stable, otherwise wobbling. This finds whether the model says the same
thing twice — one model can be steadily wrong — and the sampling is the endpoint's own. At most ten proposals
are asked about; a call takes minutes. The records are sent to the model endpoint you name, as authoring
already sends them.

A model call that fails transiently — a dropped stream, a 5xx — is tried again (`--retries`, default
one), and the review lists every retried attempt. Secrets come from the environment
(`SAEM_MODEL_API_KEY`, and `SAEM_FORMBASE_TOKEN` when something in front of Formbase asks for one),
never from the command line. This is direct authoring: the draft is a reviewed edit of the catalog
file, not a changeset — nothing is simulated or applied against the sources.

An answer says whose view it is (`answeredFor`: the person it was run as, and the agent that asked for
them, if one did) — a refusal included, since what one person may not see is not what nobody may — so it
is not taken for anyone else's once passed on.

Each source an answer cites says when saem read it (`readAt`): every source is read at the moment the
lookup is asked, as the person, so that is the time the value is as of — an agent holding the answer
knows how old the fact is. One read from a collected copy is as of an earlier time, which its source says beside it
(`asOf`: up to when the copy had caught up with the system it was collected from), and a refusal at a copy says the same:
what came to that system since was not looked at. A relation walked backwards is found through edges built ahead of time, and
its hop says when its group's edges were read from the sources (`partitionAsOf` — for edges read from a copy, up to when the copy was current): the entities it leads
to are read again as the person, so what is stated of them is current, but one that came to lead there
after that time has no edge yet and is not among the answers. After a pass that read only changed rows
(below), the time is that pass's: a row a long transaction wrote with an earlier change time may still
have no edge until the next whole pass. Every hop also cites the row the person read there
(`source`, with `readAt`): the row that holds the field naming the entity at the other end — the record of the entity
it was followed from when walked forwards, of the entity it led to when walked backwards — or, across an identity, the
row of the entity crossed to. It is what the source showed this person a moment ago; the edge that led there is
never cited, because it may have changed since and the person may no longer be allowed to open what it names.

An answer cites the record it read: by default the row's key, and where a table's rows are copies of
records kept elsewhere, the columns a type declares as its `record`. Either is one string, joined with `/`
when there are several columns. A form's projected rows are keyed by the record's own key, so relations follow it, and cited
by the document they were projected from (`"record": ["fb_doc_id"]`); a subject's `SubjectSource`
carries that choice into the declarations it drafts.

**Model access** goes through a single provider-neutral entry point, so saem runs fully
on-premises against whatever inference an organization already operates — a local model farm or a
hosted provider. Local inference is available out of the box, not required.

## Connectors

A connector reads one system that already exists and is owned by someone else, and hands
[Eyu](https://github.com/iyulab/Eyu) what it judges from: what the system declares about a subject
(Eyu's `IStructureSource`) and the records it holds (`IRecordSample`). The ports are Eyu's public
contract, not saem's, so a connector could be lifted out without being rewritten.

- **One source per connector, read-only.** A connector never writes, and never infers — entities and
  relations are Eyu's to propose from what it returns.
- **Across the process boundary.** A connector talks to its source over the source's own interface;
  it does not load the source's engine or read its storage.

`Saem.Connectors.Formbase` is the first: it reads a [Formbase](https://github.com/iyulab/Formbase)
instance over HTTP — a form type's declaration as declared structure, and its raw document stream as
records, so fields nobody has declared yet reach Eyu too. It needs Formbase 0.11.0 or later, the
first release that serves `GET /formtypes/{type}/documents`; an older instance is named as such
rather than answered with a bare status.

The records are records, not appends. Where documents name the record they belong to — a correction
is a new document under the same record key, and a retirement takes the record out — the connector
keeps each record's latest document and drops retired ones and ones whose content was erased, the same fold
Formbase's own projection applies, so a corrected record reaches Eyu once and an erased one does not reach it. Documents without a key are records of their own, which
is every document on an instance that predates record keys.

A repeated section — the lines of an order sheet, declared as a form type of its own — has no documents:
its records are cut from the parent's, one per item of the section array, carrying the parent's key
field and named by the parent document's id, a slash and the item's position, the name Formbase gives
the projected row. Its declared structure leads back to the parent through that field, and the parent's
records leave the array out. Finding the parent from the section needs Formbase 0.33.0 or later, whose
section declaration names it (`sectionOf`); on an older instance a section reads as a form type with
no documents.

Where the instance is not the only Formbase on its PostgreSQL and MorphDB, pass its namespace
(`new FormbaseConnector(http, formbaseNamespace: "…")`, sent as `Formbase-Namespace`): a connector
pointed at the wrong host then fails with `404` instead of reading someone else's documents. The
namespace only checks which host answered — it does not keep data apart. Formbase hosts sharing one
PostgreSQL and one MorphDB need a schema and a project each (`Formbase__Schema`,
`Formbase__MorphDb__ProjectId`); hosts that differ only in namespace serve the same data.

```bash
dotnet test --solution saem.slnx

# the hosts as they are shipped: builds the images, starts them, and sees that settings they could not serve are refused (needs Docker)
deploy/check-images.sh

# the live test reads a running Formbase; without one it stops and says the URL is not a Formbase host
docker run -d -p 8080:8080 ghcr.io/iyulab/formbase:0.45.0
SAEM_FORMBASE_URL=http://127.0.0.1:8080 dotnet test --solution saem.slnx -p:IncludeFormbaseLiveTests=true
```

### Query-time sources

A lookup reads its sources at the moment it is asked, through `ISourceSessions`: a session per
system, opened as the person the lookup is for, so the source — its grants and its row-level rules —
decides what comes back, and a row the person may not see is simply not there. (A source that cannot
tell people apart is read through the one login declared for its group instead, and shows anyone outside
that group nothing — see «MCP server» below.) `PersonSessions`
binds one person's login for each system the ontology names; it is made per lookup and dropped with
it.

A session reads a row by key (`ReadAsync`, what a walk does at each hop) or every row of a table in key
order (`ScanAsync`) — a pass over a whole table, for building what a group may see ahead of a question.
Either way the source's rules decide which rows come back.

`Saem.Materialization` is that pass's first step: `EdgeMaterializer` reads, through one group's sessions,
the table of every type a relation leaves and gives an edge per row whose relation field (or every one of them, when several columns key the target) holds a key — the
two entities' IRIs (`EntityIris`: the base, the type and the key, the same on every pass and with no group in
it) and the record the edge was read from, never the record's fields. A row the group may not see leaves no
edge. `FormbaseEdgeStore` keeps a group's edges in that group's own Formbase — one started over the group's
MorphDB project with a secret confined to it, so no other group's store or account reaches them. The store
names its group (`group_store`, a form type of one record): a pass, a comparison or a lookup set up with
another group's store is refused before it changes or answers from what is there. The edges
are one form type whose declaration has the edge's six text fields and nothing else; a pass sends only the
edges that changed, corrects an entity that now leads elsewhere, and retires the edges it no longer finds.
The server reads a person's groups from their token's `groups` claim and each group's store from
`Saem:Materialization` (the base IRI the pass named entities under, and each group's Formbase).

`saem-materialize` is the pass as a command a deployment schedules, one group per run: the catalog, a
sources file saying where each system is and which login the group's account uses, the group's store and
the base IRI. Each account's secret comes from the environment (`SAEM_SOURCE_SECRET_<SYSTEM>`), so a run
holds one group's secrets only. A system the relations need but the sources file does not name is refused
before the store is touched; the run reports how many edges it wrote, left unchanged and retired.
A row a whole pass does not find is not taken, on that read alone, as a row the source no longer has: a
source read while it is being emptied and filled again (a rebuild, a nightly reload) answers with part of
its table. So the first whole pass that misses a row keeps its edge, marks it, and says `N not found and
kept until the next whole pass`; the next whole pass retires the edge if it does not find the row either,
and takes the mark away if it does. A row gone for good therefore leaves its edge one pass late. An edge
goes at once where a row found says so (it leads nowhere now, or two rows are one entity) or the
relation is no longer declared, or declared otherwise. `verify` counts an edge no longer given as such
either way, and says how many of them a pass has missed already.
The first pass marks an empty store as its group's. A store that holds something and names no group — one
written by a version before stores were marked — is refused by a pass, since its edges could be another
group's; say whose it is once with `saem-materialize claim --group <name> --store <url>`. Lookups read such a
store as before. A group renamed at the issuer keeps its store, and the judgments in it, with `--from <the old
name>`.
Rows that share a key of the column their type declares as its key do not stop the pass: nothing says
which row's edge is that entity's, so the pass keeps no edge for it (one the store held is retired),
writes the rest, and reports it — the result line gains `; N contradictory, skipped`, and up to twenty of
the entities are named by IRI on the lines after it. Such a run ends with exit status 3: completed, with
contradictions to correct in the declarations or the data — apart from 0 (completed, nothing to report)
and 1 (failed: a source that could not be read still fails the whole pass). `saem-materialize check`
finds the same rows before a pass does (`duplicateKey`).

A type may declare `changedAt` — the column its source sets when a row changes (an `updated_at`). Every
pass then files, per relation leaving it, the latest change it saw, asked of the source before reading
and spelled as the source spells it; `saem-materialize --changed` reads on from there: only the rows at
or after that value, compared by the source as the column's own type, so saem's clock never enters. Each
changed row corrects or retires its own edge and the rest stand; a relation the store has no latest
change for is read whole. Identities are matched by whole passes only. A `--changed` pass cannot see a row
deleted, one the group can no longer read, two rows sharing a key unless both changed, or one a long
transaction wrote with an earlier change time —
the stale edge is only a candidate a lookup reads again as the person, so it gives no wrong answer, though
it can mark its partition `blocked` — and a whole pass, still the default, retires them: run `--changed`
often and whole passes now and then. `saem-materialize check` reports rows that leave `changedAt` empty
(`noChangeTime`), which only a whole pass reads.

`saem-materialize verify`, given a pass's own arguments, compares the group's store with the edges a pass
would give now and writes nothing: how many it holds as given, lacks, holds otherwise or holds that are no
longer given, and how many documents its projection skipped — counts only, since an edge names entities
by their keys. Its exit status is 1 when the store disagrees; running the pass rebuilds it. Rows that share
a key are reported as a pass reports them (`N contradictory`, and the entities by IRI) rather than failing
the comparison: a pass keeps no edge for such an entity, so a store that holds none for it agrees, and the
exit status is then 3 — it agrees, and there are contradictions to correct.

`saem-materialize draft --sources <file> --system <name> --out <file>` writes a first ontology file from what a source read over
OData says it holds: an entity type for each table with a key, its columns as fields, and which of them hold a number or a date. It reads
no row and asks no model. What people call things, the relations, the units, and what is better left out are not in the metadata:
a person adds them before the file is used. (`saem-author` drafts from filed forms, with a model.)

`saem-materialize check` checks the declarations against the sources as the account the sources file
names — a builder's own — and writes nothing. It reads every declared table whole and reports what only
the sources can say: a table or column that is not there, rows that share a key or have none, a number
key that spells no integer, an empty record column, and how many of each relation's values name an
entity of the type it leads to. It also notes — as a note, not a violation — a PostgreSQL table the source
applies no row-level security to: every login the source takes reads every row there. Findings hold for the rows that account may read, cite up to five
records by key (keep the report as you keep the server's logs), and the exit status is 1 when a
declaration does not hold. With `--before <file>` — the declarations a change is to replace — both are
checked against the same sources and what changes is listed after the findings: each finding whose count
differs, or that one has and the other has not, marked `WORSE` when a declaration would hold for fewer
rows. The exit status is then 1 when the change makes something worse — a change simulated against the
sources before it is put in force, beside `saem-author diff`'s breaking and additive vocabulary. `--report
<file>` also writes it all as JSON (`checkedAt`, the `catalogVersion` checked, `holds`, the `findings`
with their cited `records`, and with `--before` the `against` differences) — the file the
admin API reads.

`saem-materialize serve` keeps a group's executor running, to be asked for work instead of scheduled: the
arguments of a pass plus `--listen <url>`, and the executor does what the admin API asks of
it for that group — `verify`, `check`, `pass`, `changed-pass`, `fit` and `judge`, the commands above, `answer`, which keeps what a person said of a pair (`same`, `different` or `cannotTell`) and settles nothing, `candidates`, which lists the pairs of a person-settled identity that no one has judged yet (IRIs, scores, whether the rule was undecided, and how many people said what — the ones the rule is least sure of first), and `status`, the store's counts and times — one
job at a time. A caller sends `POST /jobs` with `{"kind": …, "requestedBy": "<who asked>", "arguments": {…}}`
(`arguments` carries a fit's `identity`, and a judgment's `identity`, `first`, `second` and `same`, and an answer's pair and `answer`) and reads
the job at `GET /jobs/{id}`: its state, its exit status and the lines the command prints; `POST
/jobs/{id}/cancel` stops it. A job's `state` is `succeeded` with `exitCode` 0 when it did its work and has
nothing to report, `succeeded` with `exitCode` 3 when a pass or a comparison did its work and found rows
that share a key, `failed` (`exitCode` 1, or 2 for a request it could not read) when it did not, `cancelled` when it was stopped by request, and `interrupted` when its executor stopped under it. Asking while a job runs is refused (`409`) and names the job in the way. The
executor reads the catalog and the sources file afresh for every job (a replaced file is taken up by the next
job; the secrets are read from the environment when the executor starts, so rotating one takes a restart),
holds the last twenty jobs, and does what the one-shot command does with them — the group's
store and the report files are what remains. With `--jobs <file>` the jobs are kept in that file too, so an
executor that starts again still answers for the jobs asked of the one before it; a job that was running when
the executor stopped is shown as `interrupted` (no `exitCode`): what it had written stays written, and running it
again finishes it. The file holds what the jobs printed and reported — a `check` report carries source values — so keep it as you keep the reports. Without `--jobs` a restart forgets them. "One job at a time" is the executor's own rule: a one-shot
command run against the same store beside it is not held back, so keep one writer per group store. A caller presents one of two bearer secrets (`SAEM_EXECUTOR_SECRET`, at least 24
characters, and `SAEM_EXECUTOR_SECRET_NEXT`, accepted too so a secret is replaced without refusing the
admin API), and the secret is sent in every request: serve over HTTPS, or over loopback behind a proxy
that ends TLS. `requestedBy` is the caller's word — the admin API puts the calling person's subject
there and the executor records it, so a judgment is filed as theirs, but the executor does not check
people; whoever holds a secret may ask in anyone's name. The admin API is told where each executor
listens by `Saem:Admin:Executors:<group>:Address` and `…:Secret`, and gives a builder what the executor
printed — except for a `check`, whose lines and report it gives without the records they cite.
A builder reads the pairs a person is yet to judge with a `candidates` job — IRIs, scores and the counts of what people answered, no
record — and files each as the same thing or two with a `judge` job; the group's things change on its next pass. To
compare the two entities, the application asks `POST /api/graph/local` for each, as the person judging, so a value
they cannot read is absent from the comparison, not filled in.

`Saem.Connectors.Postgres` and `Saem.Connectors.MySql` are the first such sources; `Saem.Connectors.Sqlite`
reads a SQLite file, which has no logins and is attached only as a declared source (opened read-only, keys
compared as SQLite casts them to text). `Saem.Connectors.CollectedCopy` reads a copy another service collected from its
source systems and serves over HTTP, and `Saem.Connectors.OData` reads an application through the OData interface it offers of itself, with
the `SourceConnector.OData` package — as the person asking, or with one account it gave saem. A copy, and an application read with an account, are also
attached only as declared sources (see «MCP server»). Where a database is
the system's interface, reading it over its own protocol, as the person, *is* talking to it over its
own interface: the session logs in with the person's credential (`PostgresSource.As(user, secret)`,
`MySqlSource.As(user, secret)` — the secret asked for when the session opens and not kept), runs in a
read-only transaction rolled back when the session ends, and pools nothing between lookups. A
connection string that names a login is refused, and so is a PostgreSQL session that logged in as a
superuser or a role with `BYPASSRLS` (`InsecureSourceRoleException`): row-level security does not apply
to such a role, so the source would hand over every row instead of deciding what the person reads. The
same holds for a table the login owns (or owns through a role it belongs to) whose row-level security
is enabled but not forced — an owner is exempt from it unless `FORCE ROW LEVEL SECURITY` is set — and
it is refused when the session first reads that table. One lookup can cross both: a work order in a
PostgreSQL MES names an item in a MySQL ERP, which names its supplier — and each person's answer, or
the hop at which it is refused, follows from what each source lets that person see.

```csharp
var mes = new PostgresSource("Host=mes;Database=postgres;SSL Mode=Require");
var sessions = new PersonSessions(new Dictionary<string, SourceOpener> { ["mes"] = mes.As("alice", ct => GetSecretAsync(ct)) });
var answer = await new LookupWalker(catalog).RunAsync(call, sessions, ct);
```

What `GetSecretAsync` returns is a password, or — for a MySQL server that logs a session in by an OpenID
Connect token (Percona Server's `auth_openid_connect`) — the person's own token, issued for that server.
PostgreSQL 18 can take such a token too (its OAuth login), but its .NET driver cannot send one yet; when it
can, the secret becomes the token there as well and nothing else in the path changes.

`Saem.Connectors.MorphDb` reads a [MorphDB](https://github.com/iyulab/MorphDB) project the same way,
with the person's token already: `MorphDbSource(http, projectId).As(token)` presents the token on every
read of its REST API (`GET`, filtered by key), MorphDB checks it against the issuer it trusts, and its
row-level security, evaluated as that person, decides which rows come back. The token is one obtained
for MorphDB's audience on that person's behalf — not the token saem was called with — and is asked for
when the session opens. A client that already carries a credential is refused. A refused read
(`401`, `403`, an unknown table) is an error; a row the person may not see is an empty answer.

```csharp
var forms = new MorphDbSource(new HttpClient { BaseAddress = new Uri("https://morphdb.internal/") }, projectId);
var sessions = new PersonSessions(new Dictionary<string, SourceOpener> { ["forms"] = forms.As(ct => ExchangeForMorphDbAsync(ct)) });
```

### MCP server

To run this server alone, in one container beside an application, see [docs/server.md](docs/server.md).

`Saem.Mcp` serves one tool, `lookup`, over MCP's Streamable HTTP transport. Its input is a lookup in
the ontology's terms — `start` (type, and key — an array where several columns are the key — or `where`: a field and its value), `path` (relations),
`read` (fields of the type the path ends at, or, when that type has no such field, of the nearest one
it passes) — and its result is the answer contract above, as structured content and as the same JSON in text, declared as the tool's
output schema. The tool's description and input schema are built from the ontology when tools are
listed, so the vocabulary a caller sees is the one its call is checked against, and the listing names
the ontology's version in its `_meta` (`saem/catalogVersion`) — the version every answer carries. A call
outside that vocabulary is a tool error, not a refusal, and so is a member the call does not declare (a limit, a comparison the
lookup does not have): the input schema's `additionalProperties: false` is enforced, not only declared. A field named
more than once in `read` is read once, and a name, key or value longer than 1,000 characters is a tool error. The server does not start with settings it could not serve — a source declared to no one,
an issuer not on HTTPS, a name under `Saem` that is no setting — and says which in the last line it writes. It warns of any system the ontology declares types
on that no source is configured for, and of a catalog it cannot read — it still starts, since the
catalog is read again on every lookup. A lookup still running at its deadline
(`Saem:Lookup:Deadline`, 10 seconds by default) is stopped and reported as not answered — a failure,
like a source that fails, never a refusal. The deadline holds when a source has stopped responding too:
the caller is answered then, and the connection left waiting is closed when its driver gives it up.

Who a lookup runs as is never an argument. Every request carries a bearer token from an issuer the
deployment trusts; the server validates it (signature, audience, and lifetime — one minute is allowed
for clocks that differ) and runs the lookup as the token's `sub`, recording the agent named in its `act` claim when an agent obtained the token on the
person's behalf (RFC 8693) — a token whose `act` claim does not name an agent is refused as naming no
person, not read as a direct call. A request without a valid token gets `401` with a pointer to the issuer
(RFC 9728 protected resource metadata). Each person then logs in to each source the way that source
can. A MorphDB source takes the person's token itself: the server exchanges the token it was called
with for one meant for that source (RFC 8693 token exchange at the same issuer, as saem's own client),
and the source checks it. A MySQL source that runs an OpenID Connect login (Percona Server's
`auth_openid_connect`) is configured under `MySqlToken` and is read the same way: the exchanged token
is the session's login, and the account is named by the token's subject. An application read over OData that names an `Audience`
is read with the exchanged token too, and decides itself which rows the person is shown. PostgreSQL sources, and MySQL
sources not configured for tokens, take a password login configured per person (PostgreSQL until its
driver can present a token). The token the request presented is kept only for the exchange and never logged.

A source that cannot tell one person from another — one login reads everything, or no login at all, as with a
SQLite file, or an application key, as with a collected copy, or one account, as with an application read over OData with the account it gave saem — has no rules of the person's for saem to read through. Such a source is attached only by a
declaration from whoever answers for its data: the one group that may see it whole (`Sources:Declared:<system>`,
its `Group` and, for a PostgreSQL or MySQL source, the one `Login` it is read with; a SQLite file under `Sqlite`
a copy under `CollectedCopies` and an application under `OData` take none). A member of that group (the token's `groups` claim) reads it through that login — and every record so read names the
group (`visibleTo`), so a consumer knows who else is shown the same; anyone else is shown
nothing of it, and a lookup that reaches it is refused as `noVisibleResult`, as when a source shows a person no row
of theirs. A member's refusal there says more: nothing was kept from them, so there is no such row (`visibleTo`). There is no default group, and a source that does tell people apart — a token source, or one with
logins per person — cannot be declared: the server refuses to start rather than blur what the source would
have decided.

An application that reads as itself — a background job with a client-credentials token, which names no groups — is declared by
name: `Accounts` beside `Group`, or instead of it, lists the subjects (`sub`) of the tokens such service accounts obtain, with most
issuers the client's id. A declared account sees the source whole, as a member does. A person's token is not taken for an account's:
one with an actor (`act`), or issued to an application other than its subject (`client_id`, `azp`), never is. Records read by an account name the
declared group in `visibleTo`, since that is who else is shown them; where only accounts are declared they name the account that
asked. An account is in no group by this, so relations built ahead of time for groups are not open to it. Declare an
account only where the issuer never gives a person the same subject.

For the materialization pass, a SQLite system in the sources file names the group it is visible to
(`"visibleTo"`), and a pass for any other group is refused before anything is read; a collected copy and an OData application do the same. A declared PostgreSQL or MySQL
source names its group the same way in the sources file, since its one login is shared: the server's declaration
and the sources file are separate settings, so the group is written in both. A sources file with one
system of each kind:

```json
{
  "erp":  { "postgres": "Host=erp;Database=erp", "user": "plant_reader" },
  "mes":  { "mysql": "Server=mes;Database=mes", "user": "shared_reader", "visibleTo": "plant" },
  "docs": { "morphdb": "https://morphdb.example/", "projectId": "3f2a8c1e-5b7d-4e19-9a60-2c4d8e7f1b05" },
  "log":  { "sqlite": "/data/line-log.db", "visibleTo": "plant" },
  "ops":  { "copy": "https://copies.example/", "visibleTo": "plant" },
  "plan": { "odata": "https://plan.example/odata/", "tokenEndpoint": "/oauth/token", "clientId": "saem", "visibleTo": "plant" }
}
```

Connection strings name no login and no password; each secret comes from `SAEM_SOURCE_SECRET_<SYSTEM>`
(`SAEM_SOURCE_SECRET_ERP` for `erp`; for a copy, its application key; for an OData application, the account's secret), and a SQLite system takes none.

A **collected copy** is a service that keeps its own copy of tables it collects from other systems and answers reads from it, so
that the systems are not asked each time. saem asks it `GET datasets/{table}/items` with the application key as a bearer token, a
condition as `{column}=eq.{value}`, `limit`, and `after` for the next page, and reads a page of `items` (each with the row as
`content`), `next`, `more` and `currentAsOf`. The type's `table` is the dataset's name, and the columns a lookup compares — the key, and any
field a start names by value — have to be copied and be ones the service takes conditions on. What to know before attaching one:

- The service knows applications and not people, so a copy is seen whole by its declared group. A system whose rules differ
  from person to person is read itself, as that person; its rules are in no copy. Tables meant for different groups are configured as
  one system for each, with a key that reads only those tables.
- An answer is as of the copy's `currentAsOf`, and says so (`asOf`). When the system behind it stops answering, the copy goes on answering and that
  time stands still.
- A service that cannot answer — the table was never collected to its end, the key no longer reads it, the column was never copied — fails the lookup; it
  is never an empty field or «no rows». A copy that keeps only recent rows returns nothing for an older one, which is refused as any row that is not there.
- A value the service says does not fit the column it is compared with (`400 invalid-read` with `fault: value-does-not-fit` — text given for a
  number, say) is the caller's to mend, and the lookup says so as it does for the other sources. Any other `fault`, or none from a service that does not give
  one, fails the lookup: the type's declaration or the service's configuration has to change, and another value would not help.
- `saem-materialize --changed` reads a copy whole.
- A table is read one way, from its copy or from the system itself: two ways would answer one question with the values of two moments. A type that
  stands on a copy says where its rows came from, `"copyOf": { "system": "plan", "table": "Orders" }`, and a catalog in which another type
  reads that table from the system itself is refused. The server warns at start of a type on a copy that does not say.

An application that offers **OData** (version 4, JSON) is read there directly, as of the moment of the question. The type's `table` is the
entity set's name and its columns are the set's properties; `Url` is the service root, under which `$metadata` has to be readable by
whoever reads the sets. Who that is, is one of two:

- **The person asking**, for an application that shows each person their own rows: `"trips": { "Url": "…", "Audience": "trips" }`. The server
  exchanges the person's token for one with that audience, and the application checks it (signature, issuer, audience, lifetime) and decides by
  its own rules. `$metadata` is read with the same token, once for each lookup that reaches the application, and what it names is used for no
  other person. A `401` or `403` fails the lookup; no row is a refusal that does not say whether there is none or the person may not see
  it. Such a source is not declared for a group. The materialization pass has no person's token, so it makes no edge from such an application and its
  sources file says so, `"trips": { "readAs": "person" }`; a relation from it is walked backwards by asking the application, as the person.
- **One account**, for what one group may see whole. The account is exchanged for a token by the OAuth 2.0 client credentials grant at
  `TokenEndpoint`, an address or a path on the service's own host. The declared group sees whatever that account may read: give it an account that
  may only read, and only what the group may see. An application whose rules differ from person to person would have them blurred this way.

What to know before attaching one:

- saem sends the application `GET` and nothing else, apart from an account's asking for its token, and asks only for the sets and columns the catalog names (`$select`).
- The service has to answer `$filter` (`eq`, `ne`, `gt`, `ge`, `and`, `or`; a listing with a condition also uses `lt` and `le`, and does without them where they are refused), `$orderby` and `$top` up to 500 on the key, on the columns
  that key the set itself, and on any field a start names by value.
- A key or value that its column's type cannot hold (text for a number, a name an enumeration has not) is the caller's to mend, and is not sent. A
  name the metadata does not hold fails the lookup, and is looked for again after a minute.
- An account the token endpoint refuses is not presented again for thirty seconds, so that lookups do not lock it.
- `saem-materialize --changed` works where a type declares `changedAt`.

Each lookup gets an id of its own — made by the server, never taken from the request (a trace id is the caller's to choose, so
calls sharing one would otherwise be one interaction); the interaction carries the request's W3C trace id beside it when there is one —
which the server logs with the person and the agent, and which each source session carries as its name (`application_name=saem/<id>`
on PostgreSQL, the `program_name` connection attribute on MySQL). The source's own record then shows,
for that id, which login it authorised — PostgreSQL's connection log, or on MySQL an audit log that
keeps connection attributes (the rig turns on Percona's `audit_log_filter` for this): the record that a
lookup ran as the person comes from the source, not only from saem.

**One lookup, for an application.** A screen that always shows the same thing of one record — the order it came from, the lot it used — has its
path and fields fixed and no model to choose them. It asks at `POST /lookup` on the same host, with the same bearer token. The body is the
`lookup` tool's input and the answer the tool's own answer, claims, sources and all:

```
POST /lookup
{ "start": { "type": "WorkOrder", "key": "WO-1" }, "path": ["producesItem"], "read": ["name"] }
```

- It is the same lookup: read as the person the token names, within the same limits and the same deadline, and logged as one interaction.
- **A refusal is an answer** (`200`): that the person can see nothing there is what was found out. An error status means that nothing was, and its
  body says why:

  | status | `reason` | |
  |---|---|---|
  | `400` | `invalid` | not a lookup in the ontology's terms — the same request fails again |
  | `401` | — | the token is missing or not accepted; no body of saem's |
  | `403` | `unavailable` | the token names no person |
  | `422` | `tooBroad`, `ambiguousKey` | more entities than a lookup may read, or several rows for one key |
  | `502` | `source`, `materializedRelations` | a source, or the relations kept for the person's group, could not be read |
  | `503` | `unavailable` | no login is set up for the source, or the call cannot be recorded |
  | `504` | `deadline` | it took longer than the server allows |
  | `500` | `internal` | it failed while no source was being read |

  `message` says the same for a person to read, and `system` and `atHop` name the source and the step where one was being asked.
- An answer is one person's view at one moment (`Cache-Control: no-store`): it is not to be kept for another person.
- Text in it that reads as an instruction to a model is not marked, as the tool's answer marks it: an application that hands the answer to a model
  uses the tool.
- `Saem.Contracts` holds the types: `LookupCall`, `LookupAnswer`, `LookupFailed`.

**Listing records, for an application.** A lookup is for one entity and what it leads to. An application that counts,
compares or draws a table needs all the records of a type, and asks for them at `POST /records` on the same host, with the same
bearer token:

```
POST /records
{ "type": "WorkOrder", "read": ["status", "qty"], "where": { "field": "status", "value": "open" } }
```

`read` may be empty (the keys alone) and `where` left out (every record). `where` is a field and its value, or how the field compares
(`is`: `equal`, `notEqual`, `less`, `atMost`, `greater`, `atLeast`, and `empty` and `notEmpty` without a value), or `all` or `any` with a list of
such conditions, one inside another as needed:

```json
{ "type": "Job", "read": [], "where": { "any": [ { "field": "done", "is": "empty" }, { "field": "done", "is": "atLeast", "value": "2026-03-01" } ] } }
```

A field and a value alone are compared by the source. Every other condition saem decides itself on what the source gave, the same way for every source:
a field declared a `number` as a number and one declared a `date` as a date (`kinds`), any other as its text and only for being equal or
empty. A day (`2026-03-31`) is the whole day, as the record writes its date. An empty field meets `empty` and nothing else, `notEqual` included. Where a record's
value cannot be compared — no date in a date field, a moment with an offset beside one without — the record is listed with the field in
`undecided`: it may or may not be one asked for, so a count says so. `MaxRecords` counts the records that meet the condition.
An OData service is asked to leave out records that are certainly none of those asked for, as far as the types its metadata declares allow it: by a
number, a date, a text or an empty field, not by `notEqual`, `notEmpty` or a value of an enumeration. Of any other source, and of a service that refuses such
a filter, saem reads the whole table, within the same deadline; so it does where one of the alternatives of an `any` cannot be asked for.

The records are read as the person the token names, by the same
sessions a lookup opens, so the source decides which of them come; a source declared visible to one group whole gives them to that group's
members and none to anyone else. An application with work to do when nobody is asking presents a token of an account of its own, which sees what
the sources grant that account and no more. What comes back is `application/x-ndjson`, one object to a line, sent as the source is read:

```json
{"kind":"start","type":"WorkOrder","system":"mes","table":"work_orders","readAt":"…","answeredFor":{"subject":"alice"},"catalogVersion":"…"}
{"kind":"record","key":"WO-1","fields":{"status":"open","qty":5}}
{"kind":"end","records":1}
```

- **Only a listing that closes with `end` is whole.** One that closes with `failed` (`reason`: `source`, `deadline`, `tooMany`, `ambiguousKey`), or stops with
  neither, is a part: do not count it. What goes wrong before the first record is the same object with an HTTP error status.
- `start` names `visibleTo` when the person sees the system whole — then no record is missing from the listing. Without it, there may be records
  this person is not shown: a count of them is a count of what this person sees.
- `end` carries `asOf` when the source is a copy: the listing is as of then. A record names in `unread` the fields whose value the projection could
  not put in the table — not empty, not stated — and in `record` the document it was read from, where the type declares one.
- Values are as the source holds them. What a code means and what a number is counted in are in the catalog (`GET /api/catalog` of the admin API).
  Text that reads as an instruction to a model is not marked here, as a lookup's is.
- `Saem:Records` holds the limits: `MaxRecords` (100,000 — a type with more is `tooMany`, never cut short in silence), `Deadline` (two minutes, the caller's own
  reading included) and `MaxConcurrent` (4 at once; one more gets `429` and `Retry-After`). Each listing reads the source through once: keep
  what you read rather than asking again for every screen.

It is no MCP tool on purpose: a model handed a whole table would add it up in its head. saem itself adds nothing up.

The server also logs one interaction per call: who asked for whom, the start type, relation and field
names (only those the ontology declares: any other is logged as `(undeclared)`), how it ended, where a refusal stopped, whether it came by the tool or over plain HTTP (`over`: `mcp` or `http`), and the
records the walk asked its sources for — `read`, `notVisible` or `failed` — each named by an HMAC of its
system, type and key under `Saem:Audit:HmacKey` (with `Saem:Audit:HmacKeyId`), never by the key; without
a key, records are not named. No value, key or label is logged. A listing is logged by its type, its fields and how many
records it sent (`operation`: `records`), not record by record. With `Saem:Audit:Ocsf` set, each
interaction is also written as an OCSF 1.9.0 API Activity event (class 6003, activity Read), one JSON
object per line under the log category `Saem.Mcp.OcsfEvents`, for a SIEM: the person is
`actor.user.uid`, the agent acting for them `ai_agent.uid` (`ai_operation` profile) with the delegation it
acts under (`delegation`: the agent's token's `jti` and `iss`, as the issuer named it), the records reached
`resources` by the same digests, and what OCSF has no attribute for under `unmapped`.

The interaction log is the record of who looked where, so a server does not run without it: if the log level
of `Saem.Mcp.InteractionLog` (or `Saem.Mcp.OcsfEvents`, with OCSF on) is raised above Information, the server
refuses to start, and a lookup that arrives after the level is raised at run time is refused before any source is read.

```json
{
  "Saem": {
    "Ontology": "ontology.json",
    "Identity": { "Authority": "https://issuer.example/realm", "Audience": "saem" },
    "Sources": {
      "Postgres": { "mes": "Host=mes;Database=postgres;SSL Mode=Require" },
      "MySql": { "erp": "Server=erp;Database=erp;SslMode=Required" },
      "MySqlToken": { "ledger": { "ConnectionString": "Server=ledger;Database=ledger;SslMode=Required", "Audience": "ledger" } },
      "MorphDb": { "forms": { "Url": "https://forms.example/", "ProjectId": "…", "Audience": "morphdb" } },
      "Sqlite": { "log": "/data/log.db" },
      "CollectedCopies": { "ops": { "Url": "https://copies.example/", "Key": "…" } },
      "OData": { "plan": { "Url": "https://plan.example/odata/", "TokenEndpoint": "/oauth/token", "ClientId": "saem", "ClientSecret": "…" },
                 "trips": { "Url": "https://trips.example/odata/", "Audience": "trips" } },
      "Declared": { "log": { "Group": "plant" }, "ops": { "Group": "plant", "Accounts": ["nightly-report"] }, "plan": { "Group": "plant" } },
      "TokenExchange": { "TokenEndpoint": "https://issuer.example/realm/token", "ClientId": "saem", "ClientSecret": "…" },
      "PasswordLogins": {
        "mes": { "alice": { "User": "alice_login", "Password": "…" } },
        "erp": { "alice": { "User": "alice_login", "Password": "…" } }
      }
    }
  }
}
```

```bash
# the live tests read a PostgreSQL and a MySQL that each enforce their own rules for two people, and
# ask the rig's issuer for each person's token to call the MCP server with
docker compose -f tests/rig/compose.yaml -f tests/rig/compose.password-login.yaml up -d --build --wait
SAEM_RIG_MES="Host=127.0.0.1;Port=19432;Database=postgres;SSL Mode=Require" \
SAEM_RIG_ERP="Server=127.0.0.1;Port=19306;Database=erp;SslMode=Required" \
SAEM_RIG_ISSUER="http://127.0.0.1:19180/rig" \
  dotnet test --solution saem.slnx -p:IncludeRigLiveTests=true
docker compose -f tests/rig/compose.yaml -f tests/rig/compose.password-login.yaml down -v
```

What these tests hold saem to is one question asked by two people, over made-up data, where the sources — not saem —
decide what each may see (`McpRigLiveTests`):

| The question | `alice` is answered | `bob` is answered |
|---|---|---|
| What does the note on work order `WO-3` say? | the note, naming the row of `mes` it was read from | refused: he was shown no such row. The note's text is in neither his answer nor saem's log |
| Who supplies the item of work order `WO-2`? | the supplier, with both steps to it: the order in `mes`, the item in `erp` | refused at the step into `erp`, naming it: he may see the order, not its item |

```bash
# the forms source: a MorphDB service that trusts the rig's issuer; saem exchanges each person's token
# for one meant for it. The tests that draft their ontology from the forms with Eyu first call a model,
# and the repeated-section one needs a Formbase image that names a section's parent (SAEM_RIG_FORMBASE_IMAGE)
docker compose -f tests/rig/compose.yaml -f tests/rig/compose.morphdb.yaml up -d --wait issuer forms
SAEM_RIG_ISSUER="http://127.0.0.1:19180/rig" SAEM_RIG_FORMS="http://127.0.0.1:19188/" \
SAEM_RIG_FORMS_MASTER_SECRET=rig-forms-master-local-only \
EYU_LLM_ENDPOINT=… EYU_LLM_API_KEY=… EYU_LLM_MODEL=… \
  dotnet test --solution saem.slnx -p:IncludeMorphDbLiveTests=true
docker compose -f tests/rig/compose.yaml -f tests/rig/compose.morphdb.yaml down -v
```

```bash
# the group tests (Group*LiveTests) read the forms source and the mes source together: both profiles up,
# both flags set — with one flag alone they are not compiled
docker compose -f tests/rig/compose.yaml -f tests/rig/compose.password-login.yaml -f tests/rig/compose.morphdb.yaml up -d --build --wait
SAEM_RIG_MES="Host=127.0.0.1;Port=19432;Database=postgres;SSL Mode=Require" \
SAEM_RIG_ERP="Server=127.0.0.1;Port=19306;Database=erp;SslMode=Required" \
SAEM_RIG_ISSUER="http://127.0.0.1:19180/rig" SAEM_RIG_FORMS="http://127.0.0.1:19188/" \
SAEM_RIG_FORMS_MASTER_SECRET=rig-forms-master-local-only \
  dotnet test --solution saem.slnx -p:IncludeRigLiveTests=true -p:IncludeMorphDbLiveTests=true
docker compose -f tests/rig/compose.yaml -f tests/rig/compose.password-login.yaml -f tests/rig/compose.morphdb.yaml down -v
```

### Admin API

`Saem.Admin` is the API the people who keep the ontology work through. saem draws no screens: the
application those people use — a catalog editor, a review queue, an operations dashboard — calls this API
with each person's token. Every request presents a bearer token for the admin API's own audience (a token
meant for the MCP server is refused); there is no sign-in, session or cookie here, and every answer is
JSON with a `default-src 'none'` content security policy. The caller gets the roles their token's groups
hold: `Saem:Admin:Roles` maps groups to `builder`, `auditor` and `reader` (`Builders`, `Auditors`, `Readers`); a role claim the token carries itself
counts for nothing. A `reader` reads the declarations in force and who it is — `GET /api/catalog`, `GET /api/catalog/graph`,
`GET /api/me` — and every other route refuses it: the role for an application that counts or lists the organization's
things by these definitions instead of keeping its own copy of them. It signs in as itself (a client-credentials token
for the admin API's audience whose `groups` name a reader group — the issuer must put that claim in a token no person
stands behind), reads no record with it, and still asks the MCP server as the person for anything about a record. `GET /api/me` says who the caller is; `GET /api/catalog` is the catalog in force in
its own file shape, and `GET /api/catalog/graph` its declaration graph — entity types and groupings as
nodes (with the system each stands on, and how many edges touch it), relations, identities and
memberships as edges. `POST /api/graph/local` takes the lookup tool's arguments and asks the MCP server
as the person looking: the person's token is exchanged at the issuer for one meant for the server
(`Saem:Admin:Lookup`), with the admin API named as the actor (RFC 8693 delegation — its own
client-credentials token as `actor_token`, so the answer's `answeredFor.actedBy` and the server's audit
record say the person asked through the admin API; `PresentActor: false` for an issuer that refuses actor
tokens), and the answer comes back as the server gives it to that person.

The admin API holds no credential to any source and no key to any group's store: what a person may read it
asks the MCP server for, as that person. Configuration: `Saem:Admin:Ontology` (the catalog file),
`Saem:Admin:Identity` (issuer, audience, the admin API's client id and secret),
`Saem:Admin:Roles`, `Saem:Admin:Lookup` (the MCP server, its audience, `PresentActor`),
`Saem:Admin:CheckReport` (the last `saem-materialize check --report` file, optional),
`Saem:Admin:Executors:<group>` (the address and secret of the group's `saem-materialize serve`, optional — the secret goes with
every request, so the address is `https`, or `http` only to this machine, unless `…:AllowPlainHttp` is set where the network between is trusted),
`Saem:Admin:Draft` and `Saem:Admin:Confirmations` (the draft a builder confirms and the file each confirmation is
recorded in — set together, optional) and `Saem:Admin:Proposals` (the proposals file `saem-author --proposals`
wrote for that draft — needs the draft, optional) and `Saem:Admin:SettledRecords` (the settled-records file
`saem-author settle --records` adds to — needs the proposals, optional).

A builder confirms a catalog draft through the API rather than by copying a file. With the settled records set, a confirmation also records what the review took of the pass's proposals — one line each in the form `saem-author settle` writes, taken or not, in the name of the person confirming — once per pass: a later confirmation of the same pass finds it already recorded. Proposals that cannot be read stop the confirmation. `GET /api/catalog/draft` reads
the draft (the file `saem-author --draft` wrote, after its review) against the catalog in force: both versions, and
each change between them, the ones that can break what was built on the catalog first. `POST /api/catalog/confirm`
with `{ "base": …, "draft": …, "acknowledgeBreaking": … }` — the versions the builder saw — replaces the catalog
file with exactly that draft, whole or not at all, and appends a line to the confirmations file (when, who, from
which version to which, how many changes break). The two go together: a record that cannot be written leaves the
catalog as it was, and a catalog that cannot be replaced leaves no record. It is refused with `409` and a `code` when the catalog in force is no
longer the base (`stale-base`) — builders write one at a time, and the second to confirm reads the draft against
the new catalog and tries again — when the draft changed since it was read (`stale-draft`), when it has nothing to
add (`nothing-to-confirm`), or when it breaks something and the builder has not acknowledged it (`breaking`); a draft
the ontology refuses is `422`. A request body with a member the admin API does not read — `acknowledgeBreakng`, say — is `400` and names it, here and in the draft, review and job requests below: a member nobody reads is not taken for "nothing said". The admin API needs write access to the catalog file and the confirmations file; the lock
covers the admin API's own writes, not an edit made to the file by other means in the same instant.

A builder writes the draft itself with `PUT /api/catalog/draft` and `{ "draft": …, "declarations": […] }` — the draft
version the builder read, and the declarations the draft file is to hold. It replaces the draft only while it is still
that one (`409`, `stale-draft`, under the same lock); `"draft": null` writes the first draft, or replaces one whose
declarations cannot be read, and is refused over a readable one. Declarations the catalog cannot hold are `422`
(`unreadable-draft`) and leave the draft as it was. The answer names the new draft version. Writing a draft puts nothing
in force: it is read and confirmed as above.

With the pass's proposals set, a builder can review them one by one first. `GET /api/authoring/review` reads each
proposal against the draft — taken (the draft holds it as proposed), edited (it holds it changed, both shown) or left
(it holds none) — with what the pass was made with. `POST /api/authoring/review` with `{ "draft": …, "take": […],
"leave": […], "edit": { … } }` — the draft version the builder saw, proposal ids such as `entityType:Supplier`, and for
`edit` an object from a proposal id to the declaration to hold in its place — puts the taken declarations in the draft
file, removes the left ones and replaces the edited ones, whole or not at all. An edit keeps the proposal's kind and name
(`400`, `other-declaration`) and must be a declaration the catalog can read (`422`, `unreadable-edit`). The draft file is the whole state of the
review: nothing else records what was decided, and confirming the draft is what puts it in force. It is refused when the
draft changed since it was read (`409`, `stale-draft`), when an id is not one of the pass's proposals, and when the review
would leave the draft inconsistent — leaving a type a kept relation joins, say (`422`, `inconsistent`). Taking a proposal
the draft already holds edited does not overwrite the edit. The same lock as confirming applies, and the admin API needs
write access to the draft file.

`GET /api/overview` says what is waiting at a glance: the catalog in force, how many declarations of each
kind it holds, and the last check — when it ran, whether every declaration held, and whether it checked
the catalog in force at all. `GET /api/check` (builders) gives that check's findings without the records
they cite: those are rows the checking account could read, which the builder asking may
not be able to read at the source; they stay in the report file.
A report file that is named and cannot be read is not "no report": the overview still answers, with `checkProblem` saying why it shows no check, and `GET /api/check` is `503`.

`GET /api/executors` (builders) lists the groups the admin API has an executor for, and
`/api/executors/<group>/jobs` starts (`POST`), lists (`GET`), reads (`…/jobs/{id}`) and cancels
(`POST …/jobs/{id}/cancel`) that group's jobs — `pass` (refresh the group's copy from the source), `changed-pass`
(only what changed), `verify`, `check`, `status`, `candidates`, `fit`, `judge` and `answer`. The admin API checks the request, names the caller as
who asked whatever the request says, and gives the executor's answer back: the only credential it holds for
this is the executor's secret, which lets it ask that executor for work and reaches neither the group's
store nor its sources. An executor that cannot be reached, or that refuses the secret, is a `502` that says
which group and does not repeat the secret. A `check` job's lines cite records by key, as its report does, so
they are not passed on as printed: its `output` is the same findings written again from the report without the
records (`outputWithheld: true` says the lines are not the executor's own), and its `report` carries the
findings with a count of the records each cited.

`POST /api/questions/<group>/next` gives the caller one question, `{ "question": { "id", "kind": "sameThing", "identity", "records", "answers" } }`:
are these two records one thing? `"question": null` says there is none for them now. `POST /api/questions/<group>/<id>/answer` with
`{ "answer": "same" | "different" | "cannotTell" | "skip" }` ends it (`204`); until then the same one comes back. No role is
needed — anyone whose token names the group is asked, and only about two records the MCP server answers that person about:
the admin API looks both up as them first, which the server's audit record shows. A question about a record they may not see is
withdrawn and not mentioned. The records are named by type and key with the fields the identity compares, and no value: the application reads those as the
person. Nor does a question say what the rule made of the pair, what others answered or why it was asked. An answer settles nothing — a builder's `judge` does, and
`candidates` counts the answers beside each pair. "Cannot tell" is an answer and is counted; "skip" is not. Questions are not jobs, so a person
answering does not wait for a pass.

#### Deploying the admin API

To try everything on one machine — the admin API, the MCP server, an executor for each of two groups, a forms source and a sample — see [docs/install.md](docs/install.md); it is for evaluation.

- **Build.** `dotnet publish src/Saem.Admin`.
- **HTTPS.** Serve it over HTTPS: every request carries a person's token. `Saem:Admin:Identity:RequireHttpsMetadata`
  (on by default) makes the issuer's discovery document be read over HTTPS too; turn it off for a local development
  issuer only.
- **What to register at the issuer.** The admin API's audience (`Saem:Admin:Identity:Audience`) must be one the issuer
  can put in a token, and the groups that map to `builder` and `auditor` must reach the token's `groups` claim. The
  application people use takes their tokens for that audience its own way. When people are to reach the MCP server
  through the admin API, register one confidential client for it with the token-exchange grant and its own
  client-credentials token allowed as the actor; it authenticates with HTTP Basic.
- **Moving from `Saem.Console`.** The host was named `Saem.Console` and served a web UI with a browser session. Rename
  the configuration section `Saem:Console` to `Saem:Admin` (and `SAEM_CONSOLE_*` to `SAEM_ADMIN_*` in the install's
  `.env`); `Identity:Scopes` and `DataProtection:*` are no longer read. The `/login` and `/logout` routes and the
  `X-Saem-Console` header are gone: a browser-based application calls the API with a token it obtains itself.

## Roadmap

Order, not dates.

**Done on the rig: query-time delegation.** Two independent relational sources that enforce their
own row-level rules, two users whose visibility differs, one question that crosses both systems — and
two different answers, each fact citing only records that user can read, each lookup shown in the log
to have run as that user. It runs over a MySQL and a MorphDB source with the person's own token —
exchanged for one meant for the source, which checks it and applies its own row rules as that person —
and over PostgreSQL with a password login per person, until its driver can present a token.

**Done on the rig: one chain from a form to an answer.** A form document accepted by Formbase and
projected into MorphDB is answered through the MCP server with the document's own id as the record its
source names — and in one run, the ontology that answer is asked in is the draft an authoring pass made
from the forms, unedited, the relation followed included.

**Started: materialization by group.** Each group's edges, and what its identities hold to be one thing,
are read through that group's own account and kept in that group's own store; a person reads only the
partitions of the groups their token names, a relation walked backwards or an identity crossed —
anywhere in a path — answers from them, and a person in no such group is refused. A pass may read only
the rows changed since the last one. An identity by a linkage rule is fitted once to what the group reads
and scored with that fit on every pass, across a PostgreSQL and a MySQL source on the rig. Embeddings, and
how to show a path whose middle hop the user may not read, stay open.

What these slices do not show is part of the plan. They run on synthetic fixtures, so they say nothing
about whether a given legacy system can be queried as its end users at all. Across the two relational
systems the relations are declared by hand, not proposed by Eyu.

**Next: a real organization's systems.** Whether people who work across those systems need it, and
whether a lookup answered as each of them is fast enough, are measured there, not on the rig — starting
with the cost the delegation model already carries on paper: one connection pool per user.

## Consumption modes

saem is self-contained and can also be integrated as middleware. All three modes run over the same
contract — the contract is the first-class output, and saem draws no screen of its own:

1. **API / MCP** — a host, an agent, or a generated application brings its own UI and reads
   grounded context from saem
2. **Client-side widget embedding** — a host application's own widgets read saem's contract
3. **Standalone** — an organization runs saem on its own and keeps and queries the ontology through
   the MCP server, the admin API and the command-line tools

## What saem is not

- **Not an app builder.** saem does not author domain entities of its own
- **Not a write path.** It does not write back to source systems; acting is the consuming system's job
- **Not a BI or reporting dashboard.** It shows relationships, not figures
- **Not an agent runtime.** The loop, session handling, and compaction belong to the agent host
- **Not a workflow execution engine**
- **Not an ETL platform, and not an LLM training tool**

## Terminology

**`saem-agent`** — a contract: a knowledge scope, the set of MCP tools it exposes, and the response
contract. API-only.

> **A name collision.** Both `vivarium` and `ironhive` use `agent` for things a `saem-agent` is not —
> a changeset-authoring harness and an execution engine, respectively. A `saem-agent` is a different
> category altogether (data, not a runtime); the prefix keeps them apart.

## Built on

- [Eyu](https://github.com/iyulab/Eyu) — the ontology inference engine; saem hands it declared
  structure and raw records, and materializes what it proposes
- [Formbase](https://github.com/iyulab/Formbase) — integrated at the container boundary, not as an
  SDK reference; it stores what saem materializes
- [vivarium](https://github.com/iyulab/vivarium) family — the changeset lifecycle (reviewing and rolling back
  an ontology change), for when builders edit the catalog concurrently; a confirmation takes an optimistic
  lock until then
- [iron-prow](https://github.com/iyulab/iron-prow) — provider-neutral inference gateway
- [lm-supply](https://github.com/iyulab/lm-supply) — local inference, available by default

One further piece is consumed as a library rather than built here: **hybrid retrieval** (vector
plus keyword search over what saem materializes).
The specific packages are not pinned in this README yet.

## License

AGPL-3.0 with a commercial license available. External contributions require a CLA.
saem does not take external AGPL/GPL dependencies.

The contract a consumer compiles into its own code — `src/Saem.Contracts`, the shape of a lookup
and its answer, and of a listing — is MIT, declared by the `LICENSE` in that directory and by its package. Calling
saem over its API or MCP surface does not make the caller a derivative of the server; the contract
is the one piece a consumer links. The CLA covers every path in the repository alike.
