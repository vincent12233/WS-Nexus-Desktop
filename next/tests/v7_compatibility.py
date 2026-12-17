"""Verify signed snapshots and pre-upgrade undo history with a v7–10 Bridge."""
from pathlib import Path
import os
from tempfile import TemporaryDirectory
from unittest.mock import patch

import capture
from backup_verify import verify
from capture import workspace


def check(previous):
    assert capture.bridge.resolve() != previous
    profile = dict(phone="+12025550126", name="历史验证")
    with TemporaryDirectory() as home:
        with patch.object(capture, "bridge", previous), workspace(home, create=True) as call:
            version = call("maintenance.upgradeReport")["当前版本"]
            assert 7 <= version <= 10
            call("customers.save", **profile)
            call("registry.save", row=dict(phone=profile["phone"], device="独立登记", slot="002"))
            rows = [dict(profile, kind="入金", day="2025-01-10", currency="USD", amount="5",
                         legacy=True, fromDatabase=True, sourceId="1", reference="ZK-D-1")]
            plan = call("mixed.preview", rows=rows)
            result = call("mixed.apply", rows=rows, revision=plan["revision"])
            assert result["count"] == 1
            before = call("maintenance.backup")["id"]

        with workspace(home) as call:
            assert verify(call, id=before)["version"] == version
            source = [dict(phone=profile["phone"], device="独立登记", role="值班", slot="002",
                           kind="手机号登记", fromDatabase=True, sheet="旧 WS · 000000000000 · 第 1 条")]
            migrated = call("registry.import", **call("registry.preview", rows=source))
            assert migrated["count"] == 1
            after = call("maintenance.backup")["id"]

        with workspace(home) as call:
            assert verify(call, id=after)["version"] == 11
            assert call("registry.list")["rows"][0]["role"] == "值班"
            history = call("registry.history", batchId=migrated["batchId"])
            assert "旧库迁移" in history["batch"]["operation"]
            call("registry.undo", batchId=migrated["batchId"], revision=history["revision"])
            assert call("registry.list")["rows"][0]["role"] == ""
            entries = call("business.entries", kind="入金")
            assert entries["total"] == 1 and not entries["totals"]
            call("mixed.undo", batch=result["batch"])
            assert call("business.entries")["total"] == 0
            assert call("customers.list")["total"] == call("registry.list")["total"] == 1


if __name__ == "__main__":
    check(Path(os.environ["PREVIOUS_BRIDGE"]).resolve(strict=True))
    print("Verified signed snapshots and undo across the encrypted workspace upgrade.")
