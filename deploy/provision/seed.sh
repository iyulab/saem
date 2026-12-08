#!/bin/sh
# The sample the install is tried on: four form types (items, work orders, readings, and notes no rule is written for) with documents filed into the source
# Formbase, the source's row rules (who sees which row), the groups' files, and the sample catalog waiting as a draft for a person
# to confirm through the admin API. A rig on synthetic rows, not data: the CANARY values are marks that must reach no one who may not
# read their row, and the readings are values that are hard to carry (see where they are filed). Safe to run again: once the sample is in, a marker says so and nothing is filed twice.
set -eu
fb="http://formbase:8080"; forms="http://forms:8080"; data=/data
[ -e "$data/seed/done" ] && { echo "sample already in"; exit 0; }
/provision/wait-http.sh "$fb/health"
master="Authorization: Bearer $SAEM_FORMS_MASTER_SECRET"; project="X-Project-Id: $SAEM_SOURCE_PROJECT_ID"
mkdir -p "$data/seed/pre" "$data/groups/g-plant" "$data/groups/g-office"

post() { curl -fsS -X "$1" "$2" -H 'Content-Type: application/json' ${4:+-H "$4"} ${3:+-d "$3"}; }
declare_type() { post PUT "$fb/formtypes/$1/declaration" "$2" >/dev/null; }
declare_type items '{"tableName":"items","declarationVersion":1,"fields":[{"name":"item_code","type":"text","nullable":false},{"name":"item_name","type":"text","nullable":false},{"name":"owner","type":"text","nullable":false}],"relations":[]}'
declare_type work_orders '{"tableName":"work_orders","declarationVersion":1,"fields":[{"name":"wo_no","type":"text","nullable":false},{"name":"item_code","type":"text","nullable":false},{"name":"qty","type":"integer","nullable":false},{"name":"owner","type":"text","nullable":false}],"relations":[{"name":"item","kind":"reference","target":"items","keyField":"item_code"}]}'

declare_type readings '{"tableName":"readings","declarationVersion":1,"fields":[{"name":"reading_no","type":"text","nullable":false},{"name":"amount","type":"decimal","nullable":true},{"name":"count","type":"integer","nullable":true},{"name":"taken_at","type":"timestamp","nullable":true},{"name":"wo_no","type":"text","nullable":true},{"name":"owner","type":"text","nullable":false}],"relations":[]}'
# Notes are a form type someone added and wrote no row rule for: the source must show its rows to no person (check: "unruled table").
declare_type notes '{"tableName":"notes","declarationVersion":1,"fields":[{"name":"note_no","type":"text","nullable":false},{"name":"owner","type":"text","nullable":false}],"relations":[]}'

ids='{}'
file_item() { # code name owner [keyed]
  id=$(post POST "$fb/formtypes/items/documents${4:+?recordKey=$1}" "$(jq -nc --arg c "$1" --arg n "$2" --arg o "$3" '{item_code:$c,item_name:$n,owner:$o}')" | jq -r .documentId)
  ids=$(printf '%s' "$ids" | jq -c --arg k "$1" --arg v "$id" '.[$k]=$v')
}
file_wo() { # wo item qty owner [keyed]
  id=$(post POST "$fb/formtypes/work_orders/documents${5:+?recordKey=$1}" "$(jq -nc --arg w "$1" --arg i "$2" --argjson q "$3" --arg o "$4" '{wo_no:$w,item_code:$i,qty:$q,owner:$o}')" | jq -r .documentId)
  ids=$(printf '%s' "$ids" | jq -c --arg k "$1" --arg v "$id" '.[$k]=$v')
}
# Alice files the plant's first items and orders (the canary item is one only she may read); bob files rows of his own, so a
# refusal for him can be told from a blanket denial.
file_item I-100 CANARY-5e02-hex-bolt alice
file_item I-200 "Hex nut M8" alice
file_item I-300 "Ball bearing 6204" alice
file_wo WO-2401 I-100 500 alice
file_wo WO-2402 I-300 40 alice
file_wo WO-2403 I-200 500 alice
file_wo WO-2404 I-300 12 alice
file_item I-400 "Washer M6" bob
file_wo WO-2501 I-100 7 bob
file_wo WO-2502 I-400 90 bob
# Pat files readings, each a value that is hard to carry. The body goes in as written (a number passed through jq may be changed):
#   R-01  an offset time is the same instant on the other side; 0.1 and 7 are exact
#   R-02  a whole number past 2^53 is exact; a decimal too fine for the store and a time finer than it keeps are not guessed at
#   R-03  a decimal with more digits than the store holds and a date in a form no one agreed on: both are left unread, not answered as empty
#   " R-06 "  a key with spaces is that key and no other
#   R-12  two documents under one key: the key says nothing for certain
file_reading() { # label body
  id=$(post POST "$fb/formtypes/readings/documents" "$2" | jq -r .documentId)
  ids=$(printf '%s' "$ids" | jq -c --arg k "$1" --arg v "$id" '.[$k]=$v')
}
file_reading readings/R-01 '{"reading_no":"R-01","amount":0.1,"count":7,"taken_at":"2026-11-29T10:00:00+09:00","wo_no":"WO-2401","owner":"pat"}'
file_reading readings/R-02 '{"reading_no":"R-02","amount":1e-30,"count":9007199254740993,"taken_at":"2026-12-31T23:59:59.99999999Z","wo_no":"WO-2402","owner":"pat"}'
file_reading readings/R-03 '{"reading_no":"R-03","amount":123456789012345678901234567890.123456789,"count":3,"taken_at":"2026. 1. 16.","wo_no":"WO-2402","owner":"pat"}'
file_reading 'readings/ R-06 ' '{"reading_no":" R-06 ","amount":1,"count":1,"taken_at":"2026-11-29T10:00:00","wo_no":"WO-2401","owner":"pat"}'
file_reading readings/R-12/1 '{"reading_no":"R-12","amount":2,"count":2,"wo_no":"WO-2401","owner":"pat"}'
file_reading readings/R-12/2 '{"reading_no":"R-12","amount":3,"count":3,"wo_no":"WO-2401","owner":"pat"}'
id=$(post POST "$fb/formtypes/notes/documents" '{"note_no":"N-01","owner":"pat"}' | jq -r .documentId)
ids=$(printf '%s' "$ids" | jq -c --arg v "$id" '.["notes/N-01"]=$v')

# Olive files for the office; pat holds an order only a plant manager may read (the second canary: its key is the mark); the
# person in no group has a row of their own.
file_item I-500 "Gasket 40mm" olive keyed
file_item I-600 "Spacer M5" nobody keyed
file_wo WO-2701 I-300 25 olive keyed
file_wo WO-2702 I-500 60 olive keyed
file_wo CANARY-8c3d-wo-restricted I-300 777 pat keyed
file_wo WO-3001 I-600 5 nobody keyed

for t in items work_orders readings notes; do post POST "$fb/formtypes/$t/projection" >/dev/null; done

# Who reads which row, one rule for each table but notes: a person sees what they filed; a group's account is its role; pat sees all;
# quinn all but pat's rows and the canary item's; olive and the office only olive's rows, and not the canary item's.
rule="owner = {{user_id}} OR {{role}} = 'g_plant' OR {{user_id}} = 'pat' OR ({{user_id}} = 'quinn' AND owner <> 'pat' AND item_code <> 'I-100') OR ({{role}} = 'g_office' AND owner = 'olive' AND item_code <> 'I-100')"
policy() { # table expression
  curl -fsS -X POST "$forms/api/security/policies" -H "$master" -H "$project" -H 'Content-Type: application/json' \
    -d "$(jq -nc --arg t "$1" --arg e "$2" '{name:("who_reads_"+$t),tableName:$t,policyType:"Select",expression:$e}')" >/dev/null
}
for t in items work_orders; do policy "$t" "$rule"; done
# The readings are all pat's: the same rule without the clauses about the canary item (a reading has no item), so pat and the plant's
# account read them, and quinn, olive, the office and the people who filed other rows do not.
policy readings "owner = {{user_id}} OR {{role}} = 'g_plant' OR {{user_id}} = 'pat' OR ({{user_id}} = 'quinn' AND owner <> 'pat') OR ({{role}} = 'g_office' AND owner = 'olive')"

# What the sources say (cited by the form document), the catalog in force (empty until a person confirms the draft), and the
# sample catalog as that draft.
printf '{"items":{"system":"forms","table":"items","keyField":"item_code","record":["fb_doc_id"]},"work_orders":{"system":"forms","table":"work_orders","keyField":"wo_no","record":["fb_doc_id"]},"readings":{"system":"forms","table":"readings","keyField":"reading_no","record":["fb_doc_id"]}}' > "$data/sources.json"
printf '[]' > "$data/catalog.json"
cp /provision/sample/draft.json "$data/draft.json"
for g in g-plant g-office; do
  jq -nc --arg p "$SAEM_SOURCE_PROJECT_ID" '{forms:{morphdb:"http://forms:8080",projectId:$p}}' > "$data/groups/$g/sources.json"
done
# The documents as filed, byte for byte: a check reads them again and they must not have changed.
printf '%s' "$ids" > "$data/seed/documents.json"
for id in $(printf '%s' "$ids" | jq -r '.[]'); do curl -fsS "$fb/documents/$id" > "$data/seed/pre/$id.json"; done
touch "$data/seed/done"
echo "sample in: $(printf '%s' "$ids" | jq 'length') documents"
