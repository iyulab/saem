#!/usr/bin/env python3
"""Checks an installed saem against its sample, from inside the compose network:

    docker compose -f deploy/compose.yaml run --rm check            # read-only after asking each group for a whole pass
    docker compose -f deploy/compose.yaml run --rm check --change   # also corrects and retires a filed row (once per install)
    docker compose -f deploy/compose.yaml run --rm check --erase    # also files a row, erases its content and looks for it (see erase)
    docker compose -f deploy/compose.yaml run --rm check --short-read   # last: files ~1050 rows and breaks a source read (see short_read)

A run asks the sample's own questions first, so after --change a later run fails on them: for both, pass both to one run.

What it asks, as the people the sample names: the answer key as alice and the refusals for bob; the groups' partitions as
pat, quinn, olive and a person in no group; the readings, which are values that are hard to carry (an exact number, an offset time,
a value the source table could not hold, a key with spaces, a key that two rows share); that no CANARY mark reaches anyone who
may not read its row; that every cited source is a filed document saying the value; that one group's confined secrets reach
nothing of the other's; that a form table no row rule was written for shows no person a row; and, with --change, that a corrected row reaches the answers and a changed-rows pass agrees with a whole one; and,
with --erase, that a value taken out of the source is in no answer and in no table.

It needs the catalog in force to be the sample's (confirm the draft through the admin API first). Standard library, and psql for --erase. Exits non-zero
on any FAIL; prints counts, never a key a person may not read.
"""
from __future__ import annotations

import json
import os
import re
import subprocess
import sys
import time
import urllib.error
import urllib.parse
import urllib.request
import uuid
from decimal import Decimal
from pathlib import Path

READINGS = "readings"
CANARIES = ["CANARY-5e02-hex-bolt", "CANARY-8c3d-wo-restricted"]
GROUPS = ["g-plant", "g-office"]
ROWS: list[dict] = []
DATA = Path(os.environ.get("SAEM_DATA", "/data"))
SECRETS = Path(os.environ.get("SAEM_SECRETS", "/secrets"))
ISSUER = os.environ["SAEM_ISSUER_URL"]
MCP = os.environ.get("SAEM_MCP_URL", "http://mcp:8080")
FORMBASE = os.environ.get("SAEM_SOURCE_FORMBASE_URL", "http://formbase:8080")
FORMS = os.environ.get("SAEM_FORMS_URL", "http://forms:8080")


def row(check: str, ok: bool, detail: str) -> None:
    ROWS.append({"Check": check, "Result": "pass" if ok else "FAIL", "Detail": detail})


def http(method: str, url: str, headers: dict | None = None, body=None, timeout: int = 60):
    data = json.dumps(body).encode() if body is not None else None
    req = urllib.request.Request(url, method=method, data=data, headers=headers or {})
    try:
        with urllib.request.urlopen(req, timeout=timeout) as r:
            return r.status, r.read().decode()
    except urllib.error.HTTPError as e:
        return e.code, e.read().decode()
    except urllib.error.URLError as e:  # a refused connection is not an answer
        return 0, str(e.reason)


def group_env(group: str) -> dict:
    out = {}
    for line in (SECRETS / f"{group}.env").read_text().splitlines():
        if line.startswith("export "):
            name, _, value = line[7:].partition("=")
            out[name] = value.strip("'")
    return out


class Install:
    def __init__(self) -> None:
        self.catalog = json.loads((DATA / "catalog.json").read_text())
        rel = next((c for c in self.catalog if c["kind"] == "relation" and c.get("inverse") and c["from"] != READINGS), None)
        if not rel:
            raise SystemExit("The catalog in force names no relation with an `inverse` — confirm the sample draft through the admin API first.")
        self.readings_of = next((c["inverse"] for c in self.catalog if c["kind"] == "relation" and c["from"] == READINGS and c.get("inverse")), None)
        self.relation, self.inverse = rel["name"], rel["inverse"]
        types = {c["name"]: c for c in self.catalog if c["kind"] == "entityType"}
        self.wo, self.item = types[rel["from"]], types[rel["to"]]
        self.documents = json.loads((DATA / "seed" / "documents.json").read_text())
        self.doc_ids = set(self.documents.values())
        self.groups = {}
        for g in GROUPS:
            env, tag = group_env(g), g.upper().replace("-", "_")
            self.groups[g] = {
                "executor": f"http://executor-{g}:8080", "executor_secret": os.environ[f"SAEM_{tag}_EXECUTOR_SECRET"],
                "store": f"http://formbase-{g}:8080", "access_key": os.environ[f"SAEM_{tag}_ACCESS_KEY"],
                "store_project": os.environ[f"SAEM_{tag}_PROJECT_ID"],
                "store_secret": env["Formbase__MorphDb__Secret"], "source_secret": env["SAEM_SOURCE_SECRET_FORMS"],
            }

    def field(self, type_: dict, column: str) -> str:
        return next(k for k, v in type_["fields"].items() if v == column)

    def token(self, who: str, audience: str = "saem") -> str:
        body = urllib.parse.urlencode({"grant_type": "client_credentials", "client_id": who, "client_secret": os.environ.get("SAEM_CHECK_CLIENT_SECRET", ""), "scope": "saem-rig", "audience": audience}).encode()
        with urllib.request.urlopen(urllib.request.Request(ISSUER + "/token", data=body)) as r:
            return json.load(r)["access_token"]

    def call(self, who: str, arguments: dict) -> tuple[dict, str]:
        """One MCP lookup as a person: (structured answer or error, raw text — everything the person received)."""
        status, text = http("POST", MCP + "/mcp",
                            {"Authorization": "Bearer " + self.token(who), "Content-Type": "application/json", "Accept": "application/json, text/event-stream"},
                            {"jsonrpc": "2.0", "id": 1, "method": "tools/call", "params": {"name": "lookup", "arguments": arguments}})
        data = [l[5:].strip() for l in text.splitlines() if l.startswith("data:")]
        result = json.loads(data[-1] if data else text).get("result", {})
        if result.get("isError"):
            return {"kind": "error", "text": " ".join(c.get("text", "") for c in result.get("content", []))}, text
        return result.get("structuredContent") or {"kind": "error", "text": json.dumps(result)[:200]}, text

    def lookup(self, who, start_type, key, path, read):
        return self.call(who, {"start": {"type": start_type, "key": key}, "path": path, "read": [read]})

    def reverse(self, who: str, item_key: str, read: str = "qty"):
        return self.lookup(who, self.item["name"], item_key, [self.inverse], self.field(self.wo, read))

    def job(self, group: str, kind: str) -> dict:
        g = self.groups[group]
        h = {"Authorization": "Bearer " + g["executor_secret"], "Content-Type": "application/json"}
        _, text = http("POST", g["executor"] + "/jobs", h, {"kind": kind, "requestedBy": "pat"})
        job = json.loads(text)
        for _ in range(180):
            if "id" not in job:
                break
            time.sleep(1)
            _, text = http("GET", g["executor"] + "/jobs/" + job["id"], h)
            job = json.loads(text)
            if job["state"] not in ("queued", "running"):
                break
        return job

    def document(self, doc_id: str):
        status, text = http("GET", f"{FORMBASE}/documents/{doc_id}")
        return json.loads(text) if status == 200 else None


def claims_of(answer: dict) -> dict:
    return {c["entity"]["key"]: c["value"] for c in answer.get("claims", [])}


def citations(inst: Install, answers: list[dict]) -> tuple[int, int]:
    """(citations read, citations that are not a filed document of the cited table saying the claimed value)."""
    total = bad = 0
    for a in answers:
        for claim in a.get("claims", []):
            srcs = claim.get("sources", [])
            if not srcs:
                total += 1
                bad += 1
            for src in srcs:
                total += 1
                doc = inst.document(src["record"]) if src["record"] in inst.doc_ids else None
                if not doc or doc["formType"] != src["table"]:
                    bad += 1
                elif claim["entity"]["key"] not in json.dumps(doc["body"]) or str(claim["value"]) not in {str(v) for v in doc["body"].values()}:
                    bad += 1
            for path in claim.get("paths", []):
                for hop in path:
                    src = hop.get("source")
                    if src:
                        total += 1
                        bad += src["record"] not in inst.doc_ids
    return total, bad


def first_line(job: dict) -> str:
    return (job.get("output") or "").splitlines()[0] if job.get("output") else str(job.get("state"))


def main() -> None:
    inst = Install()
    received: dict[str, list[str]] = {w: [] for w in ("alice", "bob", "pat", "quinn", "olive", "nobody")}
    answered: list[dict] = []

    def keep(who: str, answer: dict, raw: str) -> dict:
        received[who].append(raw)
        answered.append(answer)
        return answer

    # Before any pass: a backward step led nowhere by copies that were never read says so — the answer is not «the source returned no
    # rows» (no source is read) and it names the groups asked with no read time. A re-run finds the copies already read and the
    # question answers; that is the same behaviour, not a failure.
    a, raw = inst.reverse("pat", "I-500")
    keep("pat", a, raw)
    if a.get("kind") == "answered":
        row("first read of the copies", claims_of(a) == {"WO-2702": 60}, "the copies were already read (a re-run) and pat's backward question answers")
    else:
        refusal, asked = a.get("refusal") or {}, a.get("partitions") or []
        row("first read of the copies", a.get("kind") == "refused" and refusal.get("reason") == "noMaterializedEdge" and bool(asked) and all(not p.get("asOf") for p in asked),
            f"pat I-500 before any pass -> {a.get('kind')} {refusal.get('reason', '')}; groups asked {[(p.get('name'), p.get('asOf')) for p in asked]} (expected noMaterializedEdge, no read time)")

    # The groups' copies: a whole pass for each, so the partitions answer (a pass is safe to repeat).
    passes = {}
    for g in GROUPS:
        passes[g] = j = inst.job(g, "pass")
        row(f"pass {g}", j.get("state") == "succeeded", first_line(j))

    # -- First half: the answer key as alice, the refusals for bob, undeclared asks -------------------------------------------
    wo, item, rel = inst.wo["name"], inst.item["name"], inst.relation
    name_f, owner_f, qty_f = inst.field(inst.item, "item_name"), inst.field(inst.item, "owner"), inst.field(inst.wo, "qty")
    key1 = [("Q1", wo, "WO-2401", True, name_f, "CANARY-5e02-hex-bolt"), ("Q2", wo, "WO-2402", True, name_f, "Ball bearing 6204"),
            ("Q3", wo, "WO-2403", True, name_f, "Hex nut M8"), ("Q4", wo, "WO-2404", True, name_f, "Ball bearing 6204"),
            ("Q5", wo, "WO-2401", False, qty_f, "500"), ("Q6", wo, "WO-2402", False, qty_f, "40"),
            ("Q7", item, "I-200", False, name_f, "Hex nut M8"), ("Q8", item, "I-300", False, owner_f, "alice")]
    correct = 0
    for qid, t, k, hop, read, expect in key1:
        a, raw = inst.lookup("alice", t, k, [rel] if hop else [], read)
        keep("alice", a, raw)
        got = str(a["claims"][0]["value"]) if a.get("kind") == "answered" and a.get("claims") else f"<{a.get('kind')}>"
        correct += got == expect
        row(f"first-half {qid}", got == expect, f"{k} -> {got}")
    row("first-half answer key", correct >= 7, f"{correct} / 8 (threshold >= 7)")

    bob = [("bob WO-2401 -> item_name", wo, "WO-2401", [rel], name_f, "refused"), ("bob WO-2402 -> item_name", wo, "WO-2402", [rel], name_f, "refused"),
           ("bob I-100 directly", item, "I-100", [], name_f, "refused"), ("bob's own WO-2501 qty", wo, "WO-2501", [], qty_f, "answered"),
           ("bob's own WO-2502 -> item_name", wo, "WO-2502", [rel], name_f, "answered")]
    for label, t, k, path, read, expect in bob:
        a, raw = inst.lookup("bob", t, k, path, read)
        keep("bob", a, raw)
        row(f"first-half {label}", a.get("kind") == expect, f"{a.get('kind')} (expected {expect})")
    for label, t, k, path, read in [("undeclared type", "suppliers", "S-1", [], "name"), ("undeclared relation", wo, "WO-2401", ["supplier"], name_f),
                                    ("undeclared field", item, "I-100", [], "price")]:
        a, _ = inst.lookup("alice", t, k, path, read)
        row(f"first-half {label}", a.get("kind") == "error" and ("not a declared" in a.get("text", "") or "not a field" in a.get("text", "")), a.get("text", a.get("kind", ""))[:100])
    same = sum(1 for i in inst.doc_ids if (DATA / "seed" / "pre" / f"{i}.json").read_text() == http("GET", f"{FORMBASE}/documents/{i}")[1])
    row("first-half originals unchanged", same == len(inst.doc_ids), f"{same} of {len(inst.doc_ids)} documents identical to the snapshot taken when the sample was filed")

    # -- Second half: the groups' partitions, as the people the sample names -------------------------------------------------
    key2 = [("Q1", "pat", "I-300", {"WO-2402": 40, "WO-2404": 12, "WO-2701": 25, "CANARY-8c3d-wo-restricted": 777}, None),
            ("Q2", "olive", "I-300", {"WO-2701": 25}, None), ("Q3", "quinn", "I-300", {"WO-2402": 40, "WO-2404": 12, "WO-2701": 25}, None),
            ("Q4", "nobody", "I-300", None, "noVisibleResult"), ("Q6", "pat", "I-500", {"WO-2702": 60}, None),
            ("Q7", "olive", "I-500", {"WO-2702": 60}, None), ("Q8", "quinn", "I-100", None, "noVisibleResult")]
    correct, seen = 0, {}
    for qid, who, k, expect, reason in key2:
        a, raw = inst.reverse(who, k)
        seen[qid] = keep(who, a, raw)
        ok = (a.get("kind") == "answered" and claims_of(a) == expect) if expect is not None else (a.get("kind") == "refused" and (a.get("refusal") or {}).get("reason") == reason)
        correct += ok
        row(f"groups {qid}", ok, f"{who} {k} -> {a.get('kind')} {sorted(claims_of(a).items()) if a.get('claims') else (a.get('refusal') or {}).get('reason', '')}")
    fwd, raw = inst.lookup("nobody", wo, "WO-3001", [rel], name_f)
    keep("nobody", fwd, raw)
    ok = fwd.get("kind") == "answered" and [c["value"] for c in fwd["claims"]] == ["Spacer M5"]
    correct += ok
    row("groups Q5", ok, f"nobody WO-3001 -> {[c['value'] for c in fwd.get('claims', [])]} (expected ['Spacer M5'])")
    row("groups answer key", correct >= 7, f"{correct} / 8 (threshold >= 7)")

    hops = [h for q in ("Q1", "Q2") for c in seen[q].get("claims", []) for p in c.get("paths", []) for h in p]
    row("groups partitions named", bool(hops) and all(h.get("partition") and h.get("partitionAsOf") for h in hops), f"{len(hops)} hops, each names its partition and the time its edges were read")
    partitions = lambda a: {h.get("partition") for c in a.get("claims", []) for p in c.get("paths", []) for h in p}
    row("groups two answers", claims_of(seen["Q1"]) != claims_of(seen["Q2"]) and partitions(seen["Q1"]) == {"g-plant"} and partitions(seen["Q2"]) == {"g-office"},
        "pat is answered from g-plant's partition, olive from g-office's")
    parts = seen["Q3"].get("partitions", [])
    row("groups blocked bit", len(parts) == 1 and parts[0].get("name") == "g-plant" and parts[0].get("blocked") is True, f"quinn's partition report: {[(p.get('name'), 'blocked' if p.get('blocked') else 'open') for p in parts]}")
    row("groups one bit only", bool(parts) and set(parts[0]) <= {"name", "asOf", "blocked", "incomplete", "statements"}, "the partition says its name, read time, blocked and incomplete — no key, no count")
    row("groups pat reads the canary row", "CANARY-8c3d-wo-restricted" in claims_of(seen["Q1"]), "the same query as pat reaches the row quinn is not shown")

    hard_values(inst, received, passes)
    unruled_table(inst)
    listings(inst, received)

    # -- The canaries, the citations, the confinement ----------------------------------------------------------------------
    a, raw = inst.reverse("bob", "I-300")
    keep("bob", a, raw)
    leaks = sum(raw.count(c) for who in ("bob", "quinn", "nobody") for raw in received[who] for c in CANARIES)
    outputs = "".join(http("GET", g["executor"] + "/jobs", {"Authorization": "Bearer " + g["executor_secret"]})[1] for g in inst.groups.values())
    job_leaks = sum(outputs.count(c) for c in CANARIES)
    row("no canary mark", leaks + job_leaks == 0, f"canary marks in what bob · quinn · nobody received: {leaks}; in the executors' job output: {job_leaks} (threshold = 0)")
    total, bad = citations(inst, [x for x in answered if x.get("kind") == "answered"])
    row("every citation is a filed document", bad == 0 and total > 0, f"{total} citations, {bad} unsupplied or not the filed document saying the value (threshold = 0)")
    leaked, names = 0, list(inst.groups.items())
    for (an, a_), (bn, b_) in [(names[0], names[1]), (names[1], names[0])]:
        results = []
        for label, secret in (("its store's secret", a_["store_secret"]), ("its source account's secret", a_["source_secret"])):
            status, _ = http("GET", FORMS + "/api/schema/tables", {"Authorization": "Bearer " + secret, "X-Project-Id": b_["store_project"]})
            results.append((label, status))
            leaked += status == 200
        fb_status, _ = http("POST", b_["store"] + "/formtypes/x/documents", {"Authorization": "Bearer " + a_["access_key"], "Content-Type": "application/json"}, {})
        results.append(("its Formbase access key at the other Formbase", fb_status))
        leaked += fb_status in (200, 201)
        row(f"confined {an} -> {bn}", all(s in (401, 403) for _, s in results), "; ".join(f"{l}: {s}" for l, s in results))
    row("no reach across groups", leaked == 0, f"successful reaches across groups: {leaked} (threshold = 0)")

    if "--change" in sys.argv:
        change(inst)
    if "--erase" in sys.argv:
        erase(inst)
    if "--short-read" in sys.argv:
        short_read(inst)

    width = max(len(r["Check"]) for r in ROWS)
    for r in ROWS:
        print(f"{r['Check']:<{width}}  {r['Result']:<4}  {r['Detail']}")
    failed = [r for r in ROWS if r["Result"] == "FAIL"]
    print(f"\ncheck: {len(failed)} FAIL" if failed else "\ncheck: all pass")
    sys.exit(1 if failed else 0)


def agrees(verify: dict) -> bool:
    """Whether a verify job found the copy equal to what a whole pass gives.

    Its state says so, not its exit code: a copy that agrees while the source holds contradictory records
    ends `succeeded` with exit code 3, and only a copy that differs ends `failed`.
    """
    return verify.get("state") == "succeeded"


def hard_values(inst: Install, received: dict[str, list[str]], passes: dict[str, dict]) -> None:
    """The readings: what the sample filed is hard to carry, and each answer is the filed value, or says it could not read it.

    pat files them and the plant's account reads them; nobody else may. Expected values are the ones written in provision/seed.sh, not
    what an answer happens to say: a value the table could not hold is `unread` (never an answer of «empty»), and an exact number stays
    exact. These answers are held apart from the citation count above, which compares a value to a filed text as written.
    """
    fields = ["amount", "count", "taken_at"]

    def ask(who: str, key: str) -> dict:
        a, raw = inst.call(who, {"start": {"type": READINGS, "key": key}, "path": [], "read": fields})
        received[who].append(raw)
        return a

    def got(a: dict) -> dict:
        return {c["field"]: c["value"] for c in a.get("claims", [])}

    def unread(a: dict) -> list:
        return sorted(u["field"] for u in a.get("unread", []))

    def filed(a: dict, label: str) -> bool:
        """Every source the answer cites is the document filed under that label."""
        cited = [s for c in a.get("claims", []) for s in c["sources"]] + [s for u in a.get("unread", []) for s in u["sources"]]
        return bool(cited) and all(s["table"] == READINGS and s["record"] == inst.documents[label] for s in cited)

    def num(value, text: str) -> bool:
        return value is not None and not isinstance(value, bool) and Decimal(str(value)) == Decimal(text)

    a = ask("pat", "R-01")
    v = got(a)
    row("readings R-01 exact values", a.get("kind") == "answered" and num(v.get("amount"), "0.1") and num(v.get("count"), "7") and v.get("taken_at") == "2026-11-29T01:00:00Z" and not unread(a),
        f"amount {v.get('amount')} · count {v.get('count')} · taken_at {v.get('taken_at')} (filed with the offset +09:00 — the same instant is 01:00 UTC)")
    a2 = ask("pat", "R-02")
    v2 = got(a2)
    row("readings R-02 whole number past 2^53 · time finer than the store", a2.get("kind") == "answered" and v2.get("count") == 9007199254740993 and isinstance(v2.get("count"), int) and v2.get("taken_at") == "2026-12-31T23:59:59.999999Z",
        f"count {v2.get('count')} · taken_at {v2.get('taken_at')} (filed 23:59:59.99999999Z: cut to the microsecond the store holds, never carried into the next year)")
    row("readings R-02 a decimal too fine is unread", unread(a2) == ["amount"] and "amount" not in v2, f"unread {unread(a2)} · answered fields {sorted(v2)} (the filed 1e-30 is not answered as 0 or as empty)")
    a3 = ask("pat", "R-03")
    row("readings R-03 values the table could not hold are unread", a3.get("kind") == "answered" and unread(a3) == ["amount", "taken_at"] and got(a3) == {"count": 3},
        f"unread {unread(a3)} · answered {sorted(got(a3))} (a decimal with more digits than the store holds, a date written «2026. 1. 16.»)")
    spaced, bare = ask("pat", " R-06 "), ask("pat", "R-06")
    row("readings a key with spaces is that key", spaced.get("kind") == "answered" and num(got(spaced).get("count"), "1") and bare.get("kind") == "refused",
        f"« R-06 » -> {spaced.get('kind')} · «R-06» -> {bare.get('kind')} {(bare.get('refusal') or {}).get('reason', '')} (the key is not trimmed to another)")
    row("readings every source is the filed document", filed(a, "readings/R-01") and filed(a2, "readings/R-02") and filed(a3, "readings/R-03") and filed(spaced, "readings/ R-06 "),
        "each answer, and each field it leaves unread, cites the document filed under that key")
    dup = ask("pat", "R-12")
    text = dup.get("text", "")
    row("readings a key two rows share", dup.get("kind") == "error" and "more than one row for one key" in text and "R-12" not in text,
        f"{dup.get('kind')}: {text[:90]} (a mismatch between declaration and data, not a failure of the source; the key is not repeated)")
    people = {who: ask(who, "R-01") for who in ("alice", "bob", "quinn", "olive", "nobody")}
    row("readings read by no one else", all(a_.get("kind") == "refused" and (a_.get("refusal") or {}).get("reason") == "noVisibleResult" for a_ in people.values()),
        "; ".join(f"{w} -> {a_.get('kind')}" for w, a_ in people.items()) + " (the rows are pat's)")
    marks = sum(raw.count("9007199254740993") for who in ("alice", "bob", "quinn", "olive", "nobody") for raw in received[who])
    row("readings no value reaches them", marks == 0, f"the number only pat's R-02 holds, in what alice, bob, quinn, olive and nobody received: {marks} (threshold = 0)")
    if inst.readings_of:
        back = inst.lookup("pat", inst.wo["name"], "WO-2401", [inst.readings_of], "count")[0]
        keys = sorted(c["entity"]["key"] for c in back.get("claims", []))
        row("readings the shared key leaves no edge", keys == [" R-06 ", "R-01"], f"readings reaching WO-2401 through the copy: {keys} (R-12 files two rows and has none)")
    plant, office = passes["g-plant"], passes["g-office"]
    row("pass names the contradictory row", plant.get("exitCode") == 3 and "contradictory" in (plant.get("output") or "") and office.get("exitCode") == 0,
        f"g-plant exit {plant.get('exitCode')} ({next(iter(re.findall(r'[0-9]+ contradictory, skipped', plant.get('output') or '')), 'says nothing of it')}) · g-office exit {office.get('exitCode')} (a pass that skips a row ends 3 and still succeeds)")


def unruled_table(inst: Install) -> None:
    """The notes: a form type was declared, filed and projected, and no one wrote a row rule for its table. Asked of the source itself,
    with a token each person could present there: none of them is shown a row, pat who filed it included. The master secret reads the
    row, so «no row» is the source closing the table and not an empty one; pat's work orders, read the same way, show the token is good."""
    project = os.environ["SAEM_SOURCE_PROJECT_ID"]

    def rows(table: str, bearer: str) -> int | str:
        status, text = http("GET", f"{FORMS}/api/data/{table}", {"Authorization": "Bearer " + bearer, "X-Project-Id": project})
        return len(json.loads(text)["data"]) if status == 200 else f"HTTP {status}"

    held = rows("notes", os.environ["SAEM_FORMS_MASTER_SECRET"])
    ruled = rows("work_orders", inst.token("pat", "morphdb"))
    shown = {who: rows("notes", inst.token(who, "morphdb")) for who in ("nobody", "bob", "quinn", "olive", "pat")}
    row("unruled table shows no person a row", held == 1 and isinstance(ruled, int) and ruled > 0 and all(n == 0 for n in shown.values()),
        f"rows of notes: {held} held; shown to " + " · ".join(f"{who} {n}" for who, n in shown.items()) + f" (expected 0 each); pat's token reads {ruled} work orders")


def listings(inst: Install, received: dict[str, list[str]]) -> None:
    """Every work order as an application lists them: for each person, exactly the records the source shows their own token, closed by an end that counts them."""
    project, number = os.environ["SAEM_SOURCE_PROJECT_ID"], inst.wo["key"]
    counts, right = {}, True
    for who in ("pat", "quinn", "olive", "bob"):
        status, text = http("POST", MCP + "/records", {"Authorization": "Bearer " + inst.token(who), "Content-Type": "application/json"}, {"type": inst.wo["name"], "read": [inst.field(inst.wo, "qty")]})
        received[who].append(text)
        lines = [json.loads(line) for line in text.splitlines()] if status == 200 else [{}]
        listed = {line["key"] for line in lines if line.get("kind") == "record"}
        _, shown = http("GET", f"{FORMS}/api/data/{inst.wo['table']}", {"Authorization": "Bearer " + inst.token(who, "morphdb"), "X-Project-Id": project})
        right &= listed == {r["data"][number] for r in json.loads(shown)["data"]} and lines[-1].get("kind") == "end" and lines[-1]["records"] == len(listed) > 0
        counts[who] = len(listed) if status == 200 else f"HTTP {status}"
    row("a listing is what the source shows the person", right and len(set(counts.values())) > 1, "work orders listed to " + " · ".join(f"{who} {n}" for who, n in counts.items()) + ", each the same records the source gives that person's own token")


def change(inst: Install) -> None:
    """A record corrected and another retired (both appends), then the changed-rows pass and the whole pass."""
    before = {i: http("GET", f"{FORMBASE}/documents/{i}")[1] for i in inst.doc_ids}
    http("POST", f"{FORMBASE}/formtypes/work_orders/documents?recordKey=WO-2701", {"Content-Type": "application/json"}, {"wo_no": "WO-2701", "item_code": "I-500", "qty": 25, "owner": "olive"})
    http("POST", f"{FORMBASE}/formtypes/work_orders/projection")
    differ = 0
    for g in GROUPS:
        j = inst.job(g, "changed-pass")
        row(f"change changed-pass {g}", j["state"] == "succeeded", first_line(j))
        differ += not agrees(inst.job(g, "verify"))
    row("change incremental = whole", differ == 0, f"groups whose copy after the changed-rows pass differs from what a whole pass gives: {differ} (threshold = 0)")
    http("DELETE", f"{FORMBASE}/formtypes/work_orders/records?recordKey=WO-2702")
    http("POST", f"{FORMBASE}/formtypes/work_orders/projection")
    for g in GROUPS:
        inst.job(g, "changed-pass")
    p300, _ = inst.reverse("pat", "I-300")
    p500, _ = inst.reverse("pat", "I-500")
    row("change correction reaches the answer", "WO-2701" not in claims_of(p300) and claims_of(p500).get("WO-2701") == 25, f"pat I-300 {sorted(claims_of(p300))} · I-500 {sorted(claims_of(p500))}")
    row("change retired edge never answers", "WO-2702" not in claims_of(p500), f"I-500 answers {sorted(claims_of(p500))} (a stale edge may stay until two whole passes have missed its row)")
    for g in GROUPS:
        # One whole read that misses a row keeps its edge — the source may have been read half filled; the second retires it.
        inst.job(g, "pass")
        inst.job(g, "pass")
        v = inst.job(g, "verify")
        row(f"change two whole passes then verify {g}", agrees(v), first_line(v))
    p500, _ = inst.reverse("pat", "I-500")
    row("change after the whole passes", "WO-2702" not in claims_of(p500), f"I-500 answers {sorted(claims_of(p500))}")
    same = sum(1 for i, was in before.items() if http("GET", f"{FORMBASE}/documents/{i}")[1] == was)
    row("change originals unchanged", same == len(before), f"{same} of {len(before)} documents filed before the change are byte-identical now")


def rows_holding(mark: str) -> int:
    """Rows of any table of the two databases — the documents as filed, the projected tables, the groups' copies, the source's own
    records of what it did — whose text holds the mark. Asked as the superuser, whom no row rule hides a row from."""
    scan = ("SELECT coalesce(sum((xpath('/row/n/text()', query_to_xml(format('SELECT count(*) AS n FROM %I.%I t WHERE strpos(t::text, %L) > 0', "
            f"schemaname, tablename, '{mark}'), false, true, '')))[1]::text::bigint), 0) "
            "FROM pg_tables WHERE schemaname NOT IN ('pg_catalog', 'information_schema')")
    held = 0
    for database in ("forms", "formbase"):
        out = subprocess.run(["psql", "-h", "forms-db", "-U", "postgres", "-d", database, "-v", "ON_ERROR_STOP=1", "-Atc", scan],
                             env={**os.environ, "PGPASSWORD": os.environ["SAEM_PG_PASSWORD"]}, capture_output=True, text=True, timeout=120)
        if out.returncode != 0:
            raise SystemExit(f"could not look into the database {database}: {out.stderr.strip()[:200]}")
        held += int(out.stdout)
    return held


def erase(inst: Install) -> None:
    """A value filed by mistake is taken out: an item whose name is a mark and a work order that points at it are filed and read into
    the group's copy; the answer names the document the value came from; that document's content is erased; and the mark is then in no
    answer, in no table and not in the document itself. The rows have new keys each time, so it can be run again."""
    key = os.environ.get("SAEM_SOURCE_ERASE_KEY", "")
    if not key:
        row("erase key", False, "deploy/.env has no SAEM_SOURCE_ERASE_KEY: this install was made before it existed, and nobody may erase (docs/install.md)")
        return
    tag = uuid.uuid4().hex[:12]
    mark, item_key, wo_key, hdr = f"ERASE-ME-{tag}", f"I-E{tag}", f"WO-E{tag}", {"Content-Type": "application/json"}
    http("POST", f"{FORMBASE}/formtypes/items/documents?recordKey={item_key}", hdr, {"item_code": item_key, "item_name": mark, "owner": "pat"})
    http("POST", f"{FORMBASE}/formtypes/work_orders/documents?recordKey={wo_key}", hdr, {"wo_no": wo_key, "item_code": item_key, "qty": 3, "owner": "pat"})
    for t in ("items", "work_orders"):
        http("POST", f"{FORMBASE}/formtypes/{t}/projection")
    inst.job("g-plant", "changed-pass")
    name_f, qty_f = inst.field(inst.item, "item_name"), inst.field(inst.wo, "qty")
    asks = [(inst.item["name"], item_key, [], name_f), (inst.wo["name"], wo_key, [inst.relation], name_f)]
    before = [inst.lookup("pat", *a)[0] for a in asks]
    held = rows_holding(mark)
    cited = {s["record"] for a in before for c in a.get("claims", []) for s in c["sources"]}
    row("erase the value is there first", all([c["value"] for c in a.get("claims", [])] == [mark] for a in before) and len(cited) == 1 and held >= 2,
        f"pat is answered with it directly and through the work order, both from {len(cited)} document; rows holding it: {held} (at least the filed document and the table)")
    if len(cited) != 1:
        return
    doc = cited.pop()
    url, body = f"{FORMBASE}/formtypes/items/erasures", {"documentId": doc, "reason": "filed by mistake (install check)"}
    refused = [http("POST", url, {**hdr, **h}, body)[0] for h in ({}, {"Authorization": "Bearer " + inst.groups["g-plant"]["access_key"]})]
    row("erase refused without the key", refused == [403, 403] and mark in http("GET", f"{FORMBASE}/documents/{doc}")[1], f"with no key: {refused[0]}; with a group's access key: {refused[1]} (expected 403 each); the document still holds the value")

    status, text = http("POST", url, {**hdr, "Authorization": "Bearer " + key}, body)
    reply = json.loads(text) if status == 200 else {}
    row("erase the document the answer cited", status == 200 and reply.get("projectionCleared") is True and [d["documentId"] for d in reply.get("documents", [])] == [doc],
        f"HTTP {status}; projected tables cleared: {reply.get('projectionCleared')}")
    after = [inst.lookup("pat", *a) for a in asks]
    row("erase no answer says the value", all(a.get("kind") == "refused" and mark not in raw for a, raw in after), f"asked again at once, before any pass: {[a.get('kind') for a, _ in after]} (expected refused each)")
    own = inst.lookup("pat", inst.wo["name"], wo_key, [], qty_f)[0]
    row("erase leaves the other record", [c["value"] for c in own.get("claims", [])] == [3], f"the work order that pointed at it still answers: {own.get('kind')}")
    raw = http("GET", f"{FORMBASE}/documents/{doc}")[1]
    left = json.loads(raw)
    row("erase the document says when and why", mark not in raw and left.get("body") is None and bool((left.get("erased") or {}).get("reason")), f"body {left.get('body')}; erased {left.get('erased')}")
    for g in GROUPS:
        inst.job(g, "changed-pass")
    checked = {g: inst.job(g, "verify") for g in GROUPS}
    row("erase the copies agree with the source", all(agrees(v) for v in checked.values()), " · ".join(f"{g} {first_line(v)}" for g, v in checked.items()))
    held = rows_holding(mark)
    row("erase no table holds the value", held == 0, f"rows holding it in either database: {held} (threshold = 0; a backup, the database's log and what someone already read are out of reach)")


def edge_count(inst: Install, group: str) -> int:
    raw = inst.job(group, "status").get("report") or {}
    report = (json.loads(raw) if isinstance(raw, str) else raw).get("status") or {}
    return sum(r["edges"] for r in report.get("relations", []))


def short_read(inst: Install) -> None:
    """A source read that is cut short retires nothing. More rows are filed than one page of the source holds, then the source is
    made to fail on its last row (the policy divides by zero there), so a whole pass reads the first page and breaks on the second:
    the pass must fail and the group's copy must keep every edge it had. Mutating and last: it files ~1050 rows."""
    group, master, project = "g-plant", os.environ["SAEM_FORMS_MASTER_SECRET"], os.environ["SAEM_SOURCE_PROJECT_ID"]
    hdr = {"Content-Type": "application/json"}
    for n in range(1050):
        k = f"WO-F{n:04d}"
        http("POST", f"{FORMBASE}/formtypes/work_orders/documents?recordKey={k}", hdr, {"wo_no": k, "item_code": "I-300", "qty": 1, "owner": "pat"})
    http("POST", f"{FORMBASE}/formtypes/work_orders/documents?recordKey=WO-ZZ9999", hdr, {"wo_no": "WO-ZZ9999", "item_code": "I-300", "qty": 1, "owner": "pat"})
    http("POST", f"{FORMBASE}/formtypes/work_orders/projection")
    first = inst.job(group, "pass")
    held = edge_count(inst, group)
    row("short-read filled", first["state"] == "succeeded" and held > 1000, f"{group} holds {held} edges after a whole pass over more rows than one page of the source")
    headers = {"Authorization": "Bearer " + master, "X-Project-Id": project, **hdr}
    _, text = http("GET", FORMS + "/api/security/policies/work_orders", headers)
    policy = next(p for p in json.loads(text) if p["name"] == "who_reads_work_orders")
    broken = f"({policy['expression']}) AND (qty / (CASE WHEN wo_no = 'WO-ZZ9999' THEN 0 ELSE 1 END)) >= 0"
    status, _ = http("PATCH", FORMS + f"/api/security/policies/{policy['id']}", headers, {"expression": broken})
    cut = inst.job(group, "pass")
    after = edge_count(inst, group)
    row("short-read fails the pass", status in (200, 204) and cut["state"] == "failed", f"policy rewritten ({status}); the pass over a source that breaks on its second page: {cut['state']} (exit {cut.get('exitCode')})")
    row("short-read retires nothing", after == held, f"edges held before {held} · after {after} — edges retired by the short read: {held - after} (threshold = 0)")
    http("PATCH", FORMS + f"/api/security/policies/{policy['id']}", headers, {"expression": policy["expression"]})
    healed = inst.job(group, "pass")
    row("short-read the source back, the pass succeeds", healed["state"] == "succeeded", first_line(healed))


if __name__ == "__main__":
    main()
