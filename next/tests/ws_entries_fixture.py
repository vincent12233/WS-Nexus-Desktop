"""Synthetic V31 ledger rows, including hidden records and inconsistent deposit details."""
from legacy_ws_fixture import make as make_ws

LEDGERS = """
BEGIN;
DELETE FROM entry WHERE ref='TEST';
INSERT INTO entry VALUES
    ('WS-T-1',1,3,'2025-02-04','跟进中','样本跟票',NULL,NULL),
    ('WS-T-2',2,3,'2025-02-04','已结束','移出名单不迁移',NULL,NULL),
    ('WS-T-3',3,3,'2025-02-04','跟进中','封存不迁移',NULL,NULL),
    ('WS-T-4',4,3,'2025-02-04','跟进中','排除不迁移',NULL,NULL),
    ('WS-T-5',5,3,'2025-02-04','跟进中','身份冲突不迁移',NULL,NULL),
    ('WS-R-1',1,4,'2025-02-05','已确认','样本活动',NULL,NULL),
    ('WS-A-1',1,5,'2025-02-06','已开户','样本平台',NULL,NULL),
    ('WS-D-1',1,6,'2025-02-07','已核实','样本入金',12123,'USD'),
    ('WS-D-2',2,6,'2025-02-07','待核实','关联他人开户',500,'USD'),
    ('WS-D-3',2,6,'2025-02-07','待核实','非整数分',1.5,'USD');
INSERT INTO preference VALUES('directory.withdrawn/WS-T-2','1');
INSERT INTO ledger_sheet VALUES
    ('WS-T-1',2,'{"标的代码":"CODE1","申报数量":"1.5","单位":"份","数量更正原因":"原更正","备注":"旧业务备注"}'),
    ('WS-R-1',1,'{"报名渠道":"柜台","回表日期":"2025-02-06","审核备注":"已回表"}'),
    ('WS-A-1',1,'{"资料状态":"齐全","办理结果说明":"原开户说明"}'),
    ('WS-D-1',2,'{"关联开户":"WS-A-1","外部流水号":"WS-X-1","差异原因":"旧差异","核实说明":"旧核实"}'),
    ('WS-D-2',1,'{"关联开户":"WS-A-1"}'),
    ('WS-D-3',1,'{}');
INSERT INTO deposit_review(ref,confirmed_minor) VALUES('WS-D-1',12000),('WS-D-2',NULL),('WS-D-3',NULL);
INSERT INTO ledger_proof VALUES('WS-D-1','original.pdf',CAST('%PDF-凭证内容不迁移' AS BLOB));
COMMIT;
"""


def make(path, password, sql=""):
    return make_ws(path, password, LEDGERS + sql)


if __name__ == "__main__":
    from pathlib import Path
    from tempfile import TemporaryDirectory
    from capture import workspace
    from legacy_database import PASSPHRASE, upload

    cases = {
        "办理中": "UPDATE entry SET status='办理中' WHERE ref='WS-A-1';",
        "已取消": "UPDATE entry SET status='已取消' WHERE ref='WS-A-1';",
        "移出": "INSERT INTO preference VALUES('directory.withdrawn/WS-A-1','1');",
        "超长": "UPDATE entry SET detail=printf('%02101d',1) WHERE ref='WS-D-1';",
        "非整分": "UPDATE deposit_review SET confirmed_minor=123.4 WHERE ref='WS-D-1';",
    }
    with TemporaryDirectory() as home, workspace(home, create=True) as call:
        for case, sql in cases.items():
            path = Path(home) / (case + ".wsbackup")
            digest = make(path, PASSPHRASE, sql)
            token = upload(call, path, "ws")
            call("legacy.inspect", token=token, password=PASSPHRASE, digest=digest)
            call("legacy.scope", token=token, scope="入金")
            rows = call("legacy.page", token=token, scope="入金", offset=0)["rows"]
            row, = (r for r in rows if r["sourceId"] == "WS-D-1")
            if case == "办理中":
                assert (row["openingStatus"], row["status"], row["amount"]) == ("办理中", "待核实", "121.23")
                assert row["owner"] == "助理甲" and row["note"].index("120.00") < row["note"].index("原状态 已核实")
            else:
                assert row["skip"] and "amount" not in row and "phone" not in row, row
                assert {"非整分": "金额", "超长": "过长"}.get(case, "开户") in row["transferIssue"]
            call("legacy.cancel", token=token)
    print("WS 31 opening state and deposit precision checks passed")
