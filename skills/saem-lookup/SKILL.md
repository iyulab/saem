---
name: saem-lookup
description: How to ask saem's `lookup` tool for facts about an organisation's records, and how to read what comes back - an answer with its sources, or a refusal, which means "it does not exist" only where it says so. Use when an agent has the saem MCP server and must answer a question about people, items, orders or other declared entities.
---

# Asking saem

saem has one tool, `lookup`. It reads facts from the organisation's systems **as the person the request acts for**; each
source decides what that person may see (a source that cannot tell people apart is read only for the group declared to see it, and shows anyone else nothing). The tool's input schema is generated from the declared ontology, so the entity
types, relations and fields you may name are the ones the schema lists - **name only those**.

## Shape of a lookup

- `start` - a declared type and which entity: its key, or a declared field's value (the schema says which forms are allowed).
  Where the tool's description lists a type's key as several columns, give the key as an array of strings in that order
  (`["SO-1", "10"]`): all of them, since part of such a key names nothing.
- `path` - the relations to follow, in order; empty when you read the entity you started at.
- `read` - declared fields: each read on the entity the walk **ends at** or, when its type has no field of that name, on the nearest one it
  passes. Ask for the start's, the middle's and the end's in one lookup.

"What is the name of the item on work order WO-2401?" is: start the work-order type at `WO-2401`, follow the relation to the
item, read the item's name field. One lookup answers it; do not walk step by step with several.

## Read the answer

- `kind: answered` - facts, each a claim (`entity`, `field`, `value`) with `sources` (the record each value was read from) and the
  `path` of relations followed. **Cite sources for every value you state, and cite the sources of the hops too** (`path[].source`):
  the record that named the next entity is part of why the answer is what it is.
- `asOf` on a source - the record was read from a copy of that system, current up to that time and not up to `readAt`. State the
  value as of `asOf` when the question is about now. On a refusal it means the same: what came to the system since was not looked at.
- `unread` on an answer - fields saem read and does not state, each with a `reason` and `sources`. A field listed there is **not
  empty**: with `skippedAtProjection`, the form document the source names holds a value its projection could not put in the table.
  Say the value is in that document and was not read here; do not report the field as blank. An answer may have no claim at all and
  only `unread` fields - the entity was still found.
- `kind: refused` - the walk found nothing visible to this person, and says where. Its `statement` says what is
  known. **With `visibleTo`** in it, the person sees that system whole and it holds no such record: say there is none. **Without
  it**, the thing may be missing or merely not visible to this person, and saem cannot tell which: report exactly that, never
  "there is no such record". Never fill the gap from memory, and never call a refusal a system that did not answer - only an
  error is that; what stands before the step that failed can be asked for on its own. When the records were filed only a
  moment ago, a source that projects them (a form store, say) may not have brought them forward yet: if you can reach that
  source's own status, check it before reporting the refusal, and say so when you cannot.
- An error that says a type, relation or field is not declared means the ontology does not cover the question. Say it is outside
  what saem knows; do not rephrase until something matches by accident.
- An error that says the source returned more than one row for one key means the declared key is not unique in the data. It is
  not an outage and not a refusal: report it as that mismatch, for whoever keeps the declarations or the data to correct.
- A `key` (or each part of one) and a `where` `value` are always written as strings. An error that says the value is not one the field holds means the
  value is yours to correct (text where the field is a number, say), not that a source failed.
- Ask something the declared data cannot answer (a price nobody filed, a supplier nobody linked) and the honest answer is "this
  cannot be answered from what I can look up", not a guess.

## Limits you will meet

A step that would spread too wide, or a lookup that takes too long, is refused as such rather than cut short - narrow the start
or the path. You cannot widen your own access: the same lookup asked by someone else may answer differently.

## For whoever configures the agent

The token the agent presents decides everything: its `sub` is the person, an `act` claim names the agent acting for them, and
`groups` choose which materialized partitions are read. Give the agent the **person's** delegated token, not a service credential.
See the MCP server section of the README.
