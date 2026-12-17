"""Old-database numbers must not silently create or merge a second identity."""
from tempfile import TemporaryDirectory

from capture import workspace


def row(phone, zhike=True):
    return dict(kind="客户", name="合成主档", phone=phone, city="测试城市",
                fromDatabase=True, legacy=True, zhike=zhike)


def check(call, peer):
    existing = call("customers.save", phone="9876543210", name="合成主档")
    archived = call("customers.save", phone="00919876543211", name="封存客户")
    call("customers.archive", id=archived["id"], version=1, reason="合成封存")
    call("maintenance.exclude", phone="+919876543212")
    call("maintenance.exclude", phone="12025550130")
    call("customers.save", phone="+12025550131", name="其他客户")
    call("registry.save", row=dict(phone="9876543215", device="独立台账", slot="012"))
    register = call("registry.list")
    rows = [row("+91 98765-43210"), row("9876543211"), row("9876543212"),
            row("+12025550130", False), row("12025550131", False),
            row("9876543213"), row("919876543213"), dict(row("9876543210"), name=""), row("+919876543215")]
    preview = call("mixed.preview", rows=rows)
    for result, reason in zip(preview["rows"], ("同号", "封存", "排除", "排除", "同号", "同批次", "同批次", "姓名")):
        assert result["status"] == "异常" and reason in result["reason"], result
    assert preview["rows"][-1]["status"] == "新增"
    ws = call("mixed.preview", rows=[row("+919876543210", False)])["rows"][0]
    assert ws["status"] == "异常" and "同号" in ws["reason"]

    # Recheck ownership under the commit transaction even on the bulk insert path.
    batch = [row(f"+1202555{i:04d}", False) for i in range(100)]
    plan = call("mixed.preview", rows=batch)
    assert all(item["status"] == "新增" for item in plan["rows"])
    peer("maintenance.exclude", phone=batch[-1]["phone"][1:])
    call("mixed.apply", rows=batch, revision=plan["revision"], expect_error="重新预览")
    assert call("workspace.snapshot")["customerCount"] == 2

    # A skipped variant no longer blocks the confirmed spelling. Exact matches can fill blanks.
    accepted = [row("9876543210"), rows[5], dict(rows[6], skip=True), rows[-1]]
    preview = call("mixed.preview", rows=accepted)
    assert [r["status"] for r in preview["rows"]] == ["补齐", "新增", "跳过", "新增"]
    result = call("mixed.apply", rows=accepted, revision=preview["revision"])
    assert result["count"] == 3 and result["issues"] == 0
    assert call("customers.detail", id=existing["id"])["row"]["city"] == "测试城市"
    assert {r["phone"] for r in call("customers.list")["rows"]} == {
        "9876543210", "+12025550131", "9876543213", "+919876543215"}
    call("mixed.undo", batch=result["batch"])
    assert call("customers.detail", id=existing["id"])["row"]["city"] == ""
    assert call("registry.list") == register


if __name__ == "__main__":
    with TemporaryDirectory() as home, workspace(home, create=True) as owner, workspace(home) as other:
        check(owner, other)
    print("Database migration alias conflicts, revalidation, undo and phone-ledger isolation passed.")
