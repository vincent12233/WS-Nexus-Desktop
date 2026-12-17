"""Independent registry samples in original WS V31 and Zhike 6.1 test databases."""
from contextlib import closing
import json
import sqlite3

from legacy_ws_fixture import make as ws_database
from legacy_zhike_fixture import make as zhike_database


def make_ws(path, password, sql=""):
    return ws_database(path, password, """
        DELETE FROM phone_registry;
        INSERT INTO phone_registry VALUES
          ('+12025550102','多开手机2','002','外勤','柜台','2025-02-03 09:20:00'),
          ('+12025550101','多开手机1','001','助理','本地','2025-02-03 09:20:00'),
          ('+999','多开手机3','003','测试','线下','2025-02-03 09:20:00');
        """ + sql)


def make_zhike(path, rows=None):
    zhike_database(path)
    if rows is None:
        rows = [
            dict(id=f"PR-{i}", device=f"多开手机{slot}", code=f"{slot:03d}", phone=phone,
                 role="助理", channel="测试渠道", note="独立备注" if i <= 2 else "",
                 createdAt="2025-02-01T10:10:10.000Z", updatedAt="2025-02-03T09:20:00.000Z",
                 privateField="无关字段不迁移")
            for i, (phone, slot) in enumerate([
                ("009876543210", 3), ("009876543210", 3), ("9876543210", 4),
                ("919876543210", 5), ("", 6), ("2025550175", 7), ("2025-02-03", 8)
            ], start=1)
        ]
    with closing(sqlite3.connect(path)) as db, db:
        data = dict(phoneRegistry=rows, settings=dict(token="凭证不迁移"))
        db.execute("UPDATE app_state SET json=json_patch(json,?) WHERE id=1", (json.dumps(data, ensure_ascii=False),))
