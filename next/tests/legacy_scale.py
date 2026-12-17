"""Large synthetic migration, including off-page audit lookups and reversing every batch."""
from contextlib import closing
from hashlib import sha256
from pathlib import Path
import sqlite3
from tempfile import TemporaryDirectory
from time import monotonic

from capture import workspace
from legacy_database import upload
from legacy_zhike_fixture import make


def check(call, path):
    make(path)
    with closing(sqlite3.connect(path)) as source, source:
        source.execute("""
            WITH RECURSIVE nums(i) AS (SELECT 1 UNION ALL SELECT i+1 FROM nums WHERE i<10000)
            INSERT INTO customers(id,phone_normalized,name,data_json)
            SELECT printf('A%05d',i),printf('77000%05d',i),'样本'||i,
                json_object('id',printf('A%05d',i),'phone',printf('77000%05d',i),'name','样本'||i) FROM nums
        """)
    digest = sha256(path.read_bytes()).hexdigest().upper()
    call("registry.save", row=dict(phone="7700000001", device="独立登记", slot="001"))
    register = call("registry.list")
    start = monotonic()
    token = upload(call, path, "zhike")
    info = call("legacy.inspect", token=token)
    assert info["digest"] == digest and info["eligible"] == 10003
    batches, seen = [], set()
    for offset in range(0, info["eligible"], info["pageSize"]):
        rows = call("legacy.page", token=token, offset=offset)["rows"]
        seen.update(row["sourceId"] for row in rows)
        plan = call("mixed.preview", rows=rows)
        result = call("mixed.apply", rows=rows, revision=plan["revision"])
        batches.append(result["batch"])
        assert result["count"] == sum(not row.get("skip") for row in rows) and result["issues"] == 0
        last = rows[-1]["sourceId"]
        details = call("mixed.details", batch=batches[-1], query=last)
        assert details["total"] == 1 and details["rows"][0]["sourceId"] == last
    call("legacy.cancel", token=token)
    assert len(seen) == 10003 and len(batches) == 21 and call("customers.list")["total"] == 10002
    print("Read, preview, apply and find across 21 batches:", round(monotonic() - start, 2), "s")
    assert call("registry.list") == register and call("business.entries")["total"] == 0
    for batch in reversed(batches):
        call("mixed.undo", batch=batch)
    assert call("customers.list")["total"] == 0 and call("registry.list") == register
    assert sha256(path.read_bytes()).hexdigest().upper() == digest
    print("Original file, phone registry, no business and all 21 rollbacks verified.")


if __name__ == "__main__":
    with TemporaryDirectory() as home, workspace(home, create=True) as call:
        check(call, Path(home) / "synthetic.sqlite")
