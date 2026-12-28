using System.Text.Json;

namespace Saem.Contracts;

/// <summary>
/// The answer contract as a JSON Schema (draft 2020-12): what <see cref="ContractJson"/> writes for a
/// <see cref="LookupAnswer"/>. The rules the constructors hold — a claim names at least one source, an
/// answer states at least one claim or one field it does not state, candidates are two or more — are held here too, so a consumer that
/// validates against the schema refuses what the contract cannot build. saem declares it as its tool's
/// output schema.
/// </summary>
public static class ContractSchema
{
    /// <summary>The schema of a lookup's answer.</summary>
    public static JsonElement Answer { get; } = JsonElement.Parse(AnswerText);

    private const string AnswerText = """
        {
          "$schema": "https://json-schema.org/draft/2020-12/schema",
          "title": "saem lookup answer",
          "type": "object",
          "required": ["kind"],
          "properties": {
            "kind": { "enum": ["answered", "refused", "candidates"] },
            "answeredFor": { "$ref": "#/$defs/viewer" },
            "catalogVersion": { "type": "string" },
            "partitions": { "type": "array", "items": { "$ref": "#/$defs/partitionRead" } },
            "startedAt": {
              "$ref": "#/$defs/candidate",
              "description": "The entity the walk started at, where the start was named by what it is called: its key and its name in full."
            },
            "stopped": {
              "type": "array",
              "minItems": 1,
              "items": { "$ref": "#/$defs/stoppedWalk" },
              "description": "Ways of the walk that ended at a record whose field names no next entity. The record was read; no source was asked for a next one."
            }
          },
          "oneOf": [
            {
              "properties": {
                "kind": { "const": "answered" },
                "claims": { "type": "array", "items": { "$ref": "#/$defs/claim" } },
                "unread": {
                  "type": "array",
                  "minItems": 1,
                  "items": { "$ref": "#/$defs/unreadField" },
                  "description": "Fields read on an entity the lookup found that are not stated, each with why. A field here has no claim."
                }
              },
              "required": ["kind", "claims"],
              "anyOf": [
                { "properties": { "claims": { "minItems": 1 } } },
                { "required": ["unread"] }
              ]
            },
            {
              "properties": {
                "kind": { "const": "refused" },
                "refusal": { "$ref": "#/$defs/refusal" }
              },
              "required": ["kind", "refusal"]
            },
            {
              "properties": {
                "kind": { "const": "candidates" },
                "entities": { "type": "array", "minItems": 2, "items": { "$ref": "#/$defs/candidate" } }
              },
              "required": ["kind", "entities"]
            }
          ],
          "$defs": {
            "entityKey": {
              "type": "object",
              "required": ["type", "key"],
              "properties": { "type": { "type": "string" }, "key": { "anyOf": [{ "type": "string" }, { "type": "array", "items": { "type": "string" }, "minItems": 2 }] } }
            },
            "viewer": {
              "type": "object",
              "required": ["subject"],
              "properties": { "subject": { "type": "string" }, "actedBy": { "type": "string" } }
            },
            "sourceRecord": {
              "type": "object",
              "required": ["system", "table", "record"],
              "properties": {
                "system": { "type": "string" },
                "table": { "type": "string" },
                "record": { "type": "string" },
                "readAt": { "type": "string", "format": "date-time" },
                "asOf": {
                  "type": "string",
                  "format": "date-time",
                  "description": "Present when the record was read from a copy collected from the source: the value is as of this time, not readAt."
                },
                "visibleTo": {
                  "type": "string",
                  "description": "Present when the source is declared visible to this group whole: every member is shown the same."
                },
                "projection": { "$ref": "#/$defs/sourceProjection" }
              }
            },
            "hop": {
              "type": "object",
              "required": ["relation", "from", "to"],
              "properties": {
                "relation": { "type": "string" },
                "from": { "$ref": "#/$defs/entityKey" },
                "to": { "$ref": "#/$defs/entityKey" },
                "partition": { "type": "string" },
                "partitionAsOf": { "type": "string", "format": "date-time" },
                "identity": { "enum": ["automatic", "confirmed"] },
                "source": { "$ref": "#/$defs/sourceRecord" }
              }
            },
            "claim": {
              "type": "object",
              "required": ["entity", "field", "value", "sources", "paths"],
              "properties": {
                "entity": { "$ref": "#/$defs/entityKey" },
                "field": { "type": "string" },
                "fieldLabel": { "type": "string", "description": "What people call the field, as the ontology declares it." },
                "value": {},
                "sources": { "type": "array", "minItems": 1, "items": { "$ref": "#/$defs/sourceRecord" } },
                "paths": { "type": "array", "minItems": 1, "items": { "type": "array", "items": { "$ref": "#/$defs/hop" } } },
                "fieldKind": { "enum": ["text", "freeText", "number", "date", "key"] },
                "meaning": { "type": "string", "description": "What the value, a code, stands for, as the ontology declares it." },
                "unit": { "$ref": "#/$defs/valueUnit" }
              }
            },
            "valueUnit": {
              "type": "object",
              "required": ["value"],
              "description": "What the number is counted in. A null value: the unit was to be read and was not found, so it is not known.",
              "properties": {
                "value": { "type": ["string", "null"] },
                "source": { "$ref": "#/$defs/sourceRecord", "description": "The record read for the unit; absent where the ontology says the unit, or no record that would say it was shown." }
              }
            },
            "unreadField": {
              "type": "object",
              "required": ["entity", "field", "reason", "sources"],
              "properties": {
                "entity": { "$ref": "#/$defs/entityKey" },
                "field": { "type": "string" },
                "fieldLabel": { "type": "string" },
                "reason": {
                  "enum": ["skippedAtProjection"],
                  "description": "skippedAtProjection: the form document this record cites holds a value the projection could not put in the table; read the document."
                },
                "sources": { "type": "array", "minItems": 1, "items": { "$ref": "#/$defs/sourceRecord" } }
              }
            },
            "stoppedWalk": {
              "type": "object",
              "required": ["atHop", "relation", "entity", "field", "source"],
              "properties": {
                "atHop": { "type": "integer", "minimum": 1 },
                "relation": { "type": "string" },
                "entity": { "$ref": "#/$defs/entityKey" },
                "field": { "type": "string" },
                "fieldLabel": { "type": "string" },
                "source": { "$ref": "#/$defs/sourceRecord" },
                "unread": {
                  "enum": ["skippedAtProjection"],
                  "description": "Present when the field is not empty: the document the record cites holds a value the table does not."
                }
              }
            },
            "refusal": {
              "type": "object",
              "required": ["reason", "atHop", "system", "statement"],
              "properties": {
                "reason": { "enum": ["noVisibleResult", "noMaterializedPartition", "noMaterializedEdge", "nothingToFollow"] },
                "atHop": { "type": "integer", "minimum": 0 },
                "relation": { "type": ["string", "null"] },
                "system": { "type": "string" },
                "statement": { "type": "string" },
                "projection": { "$ref": "#/$defs/sourceProjection" },
                "asOf": {
                  "type": "string",
                  "format": "date-time",
                  "description": "Present when a copy collected from the source was asked: what came to the source after this time was not looked at."
                },
                "soughtIn": {
                  "type": "array",
                  "minItems": 1,
                  "items": { "type": "string" },
                  "description": "Present when the start was named by what it is called: the fields its words were looked for in, as they were given."
                },
                "visibleTo": {
                  "type": "string",
                  "description": "Present when the person was asked for as one of the group the system is declared visible to whole: nothing was kept from them, so what was not found is not there."
                }
              }
            },
            "candidate": {
              "type": "object",
              "required": ["entity", "source"],
              "properties": {
                "entity": { "$ref": "#/$defs/entityKey" },
                "source": { "$ref": "#/$defs/sourceRecord" },
                "fields": {
                  "type": "array",
                  "minItems": 1,
                  "items": {
                    "type": "object",
                    "required": ["field", "value"],
                    "properties": {
                      "field": { "type": "string" },
                      "fieldLabel": { "type": "string" },
                      "value": {},
                      "fieldKind": { "enum": ["text", "freeText", "number", "date", "key"] },
                      "meaning": { "type": "string" },
                      "unit": { "$ref": "#/$defs/valueUnit" },
                      "unread": { "enum": ["skippedAtProjection"] }
                    }
                  }
                }
              }
            },
            "sourceProjection": { "enum": ["notProjected", "stale", "unverified", "incomplete"] },
            "partitionRead": {
              "type": "object",
              "required": ["name", "blocked", "incomplete", "statements"],
              "properties": {
                "name": { "type": "string" },
                "asOf": { "type": ["string", "null"], "format": "date-time" },
                "blocked": { "type": "boolean" },
                "incomplete": { "type": "boolean" },
                "statements": { "type": "array", "items": { "type": "string" } }
              }
            }
          }
        }
        """;
}
