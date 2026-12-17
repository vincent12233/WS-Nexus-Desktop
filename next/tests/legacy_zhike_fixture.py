"""Minimal, synthetic Zhike 6.1 workspace. No old application or real data required."""
from contextlib import closing
import json
import sqlite3


def make(path):
    # Same primary keys, row projection and version as the 6.1 migration manifest.
    with closing(sqlite3.connect(path)) as db, db:
        db.executescript("""
            PRAGMA journal_mode=WAL;
            PRAGMA user_version=34;
            CREATE TABLE schema_migrations(version INTEGER PRIMARY KEY, applied_at TEXT NOT NULL,
                description TEXT NOT NULL, checksum TEXT NOT NULL);
            INSERT INTO schema_migrations VALUES(34,'2026-02-03','Account scoped selected own group messages and confirmed participant reads',
                'd39cb271909b9c243848bab46059a181260519b0c9212d0f9a40aeee79647043');
            CREATE TABLE app_state(id INTEGER PRIMARY KEY CHECK(id=1), json TEXT NOT NULL,
                updated_at TEXT NOT NULL, revision INTEGER NOT NULL DEFAULT 0);
            CREATE TABLE customers(id TEXT PRIMARY KEY, phone_normalized TEXT NOT NULL DEFAULT '',
                name TEXT NOT NULL DEFAULT '', source TEXT NOT NULL DEFAULT '', assistant TEXT NOT NULL DEFAULT '',
                status TEXT NOT NULL DEFAULT '', stage TEXT NOT NULL DEFAULT '',
                deleted INTEGER NOT NULL DEFAULT 0, data_json TEXT NOT NULL);
            CREATE UNIQUE INDEX idx_customers_phone_active ON customers(phone_normalized)
                WHERE deleted=0 AND phone_normalized<>'';
            CREATE TABLE ws_group_exclusions(phone TEXT PRIMARY KEY NOT NULL, name TEXT NOT NULL DEFAULT '',
                note TEXT NOT NULL DEFAULT '', created_at TEXT NOT NULL);
            -- The 027 capture schema contains a JSON check even in a workspace without WS data.
            CREATE TABLE ws_capture_receipts(receipt_json TEXT NOT NULL CHECK(json_valid(receipt_json))) STRICT;
            CREATE TABLE crm_identity_conflicts(id TEXT PRIMARY KEY, canonical_phone TEXT NOT NULL,
                customer_ids_json TEXT NOT NULL DEFAULT '[]', status TEXT NOT NULL DEFAULT 'open',
                reason TEXT NOT NULL DEFAULT '', created_at TEXT NOT NULL, updated_at TEXT NOT NULL);
            CREATE TABLE customer_merges(id TEXT PRIMARY KEY, survivor_id TEXT NOT NULL, duplicate_id TEXT NOT NULL,
                canonical_phone TEXT NOT NULL, reason TEXT NOT NULL, status TEXT NOT NULL,
                changes_json TEXT NOT NULL, created_at TEXT NOT NULL, undone_at TEXT NOT NULL DEFAULT '');
            INSERT INTO ws_group_exclusions VALUES('2025550175','','','2026-02-03');
            INSERT INTO customer_merges VALUES('M1','Z-02','Z-06','2025550172','合并','committed','{}','2026-02-03','');
        """)
        rows = [
            dict(id="Z-01", name="知客样本甲", rawPhone="+91 98765 43210", phone="9876543210",
                 city="Mumbai", occupation="教师", age=35, investor=True, investment_years=3,
                 vipNumber="V-007", hot=True, qualification="A级", tags=["样本", "回访"],
                 group="G-07", status="已进群", phase="新客户", source="广告", page="P-01",
                 registered="2026-02-03T11:02:00+08:00", lastFollow="2026-02-04", due="2026-02-10",
                 note="知客备注甲", ticket=True, deposit=True, amount=1000, unknown="敏感字段不迁移"),
            dict(id="Z-02", name="知客样本乙", phone="2025550172", investor=False),
            dict(id="Z-03", name="知客号码冲突", phone="2025550173", rawPhone="2025550193"),
            dict(id="Z-04", name="回收站不迁移", phone="2025550174", deleted=True),
            dict(id="Z-05", name="排除号码不迁移", phone="2025550175"),
            dict(id="Z-06", name="合并副档不迁移", phone="2025550172", deleted=True,
                 duplicateOf="Z-02", customerMergeId="M1"),
        ]
        state = dict(customers=rows, phoneRegistry=[dict(phone="2025550199", note="独立登记不迁移")])
        db.execute("INSERT INTO app_state VALUES(1,?,'2026-02-03',1)", (json.dumps(state, ensure_ascii=False),))
        for row in reversed(rows):
            db.execute("INSERT INTO customers VALUES(?,?,?,?,?,?,?,?,?)", (
                row["id"], row["phone"], row["name"], row.get("source", ""), row.get("assistant", ""),
                row.get("status", ""), row.get("phase", ""), row.get("deleted", False),
                json.dumps(row, ensure_ascii=False)))
