# saem Constitution

> The boundaries every maintainer of this project shares: what saem is, what it is not, and what it
> does not yet claim. These are not task instructions — they are the reference point to return to
> when a judgment could go either way. The [README](../README.md) explains the same boundaries in
> prose; this document states them as clauses, so a proposal can be checked against a numbered rule.

---

## 1. Explainability is non-negotiable

Every claim saem returns reduces to the source records it was read from and the path that reached
them. A response is a structure of claim, sources and path, and **a claim with no source cannot be
expressed** — the format cannot carry a violation. When a lookup returns nothing, saem refuses; it
does not invoke a model to fill the gap.

This has a price, and the clause includes it: coverage, latency, and synthesis. A conclusion drawn
across several facts lives in no single record, so it is the consumer's to draw, not saem's to vouch
for. The guarantee reaches as far as what saem returns: an application that turns a claim into its own
sentence or screen keeps the sources and the path by carrying the structure on, and saem cannot
enforce that it does. *(Amended 2026-12-05.)*

## 2. Authorization is not reimplemented

Record bodies are read with the credentials of the person asking, or of the person an AI is asking
for. Row- and field-level rules are the source system's, enforced by the source system — saem keeps
no copy of them to evaluate elsewhere.

A source that cannot tell people apart has no such rules to read through. It is attached only when
whoever answers for its data declares the one group that may see it whole; saem then answers from it
for that group's members and shows anyone else nothing of it. That is saem enforcing a declaration,
not reimplementing a source's rules — and a source that does tell people apart is never read this
way. *(Amended 2026-12-09.)*

Read this clause together with clause 4: it states the design, and clause 4 states how far that
design has been shown.

## 3. Read-only toward source systems

saem never writes to a system it reads. What must be recorded goes into saem's own space, and that
space is bounded by the reducibility rule: every ontology instance node reduces to at least one
source record, and a concept that exists only in the organization exists only as a grouping of such
records, carrying no facts of its own.

## 4. What saem does not yet claim

Permission enforcement — at query time and at materialization — is a design, not a demonstrated
property, until it is shown against real source systems. Until then every statement about it is
written as a goal, not as a result. Showing the mechanism over synthetic sources is a step toward
that, and is described as exactly that step, not as the property itself.

## 5. The contract is saem's; the screens are not

saem's surfaces are the answer contract (the MCP server and its documented shape), the listing by which
an application reads the records of one declared type as the person it acts for, the admin API, and the
command-line tools. A listing gives records and never a figure made of them: counting, comparing and
ranking are the application's (clause 7). saem draws no screens: a chat, a widget, a builder's workbench or a view
of the ontology is built by the application that consumes saem, over the same contract and admin API
any consumer uses — nothing reads around them. *(Amended 2026-12-05, 2026-12-24.)*

## 6. Not an agent runtime

saem serves facts over a contract. The loop, sessions, compaction, and synthesis across facts belong
to the consumer.

## 7. Permanent non-goals

saem is not, and will not become:

- an app builder — it authors no domain entities of its own;
- a write path back to source systems — acting is the consuming system's job;
- a BI or reporting dashboard — it shows relationships, not figures;
- a workflow execution engine;
- an ETL platform, or an LLM training tool.

## 8. Order, not dates

The roadmap states sequence only. A date in a public document is a re-check deadline for a claim
about the world, never a delivery promise.

## 9. Amendment

1. A change to these clauses is proposed with evidence — from the code, or from what was observed.
2. Which side is right is settled first: if a clause is wrong, the clause is amended; if the project
   has drifted from a clause, the project is fixed.
3. An amendment is confirmed by the maintainer.
4. An amendment is complete when every document stating the same fact says it the same way, and the
   amended clause carries its date.
