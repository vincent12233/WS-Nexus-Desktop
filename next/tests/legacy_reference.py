"""Synthetic old-database ledger rows, through the real mixed import transaction."""
from tempfile import TemporaryDirectory

from capture import workspace


def check(call):
    first = dict(phone="+12025550121", name="模拟甲")
    other = dict(phone="+12025550122", name="模拟乙")
    for customer in (first, other):
        call("customers.save", **customer)

    def row(kind, ref, **fields):
        return dict(first, kind=kind, reference=ref, day="2025-01-02",
                    fromDatabase=True, legacy=True, sourceId=ref, **fields)

    opening = row("开户", "O1", title="平台甲", status="已开户")
    linked = row("入金", "D1", currency="USD", amount="12.50", external="AB-19",
                 openingReference="O1", openingTitle="平台甲", openingDay=opening["day"], openingStatus="已开户")
    deposit = row("入金", "D2", currency="USD", amount="20")
    purchase = row("跟票", "T1", title="示例", direction="买入", quantity="1")
    sale = row("跟票", "T2", title="示例", direction="卖出", quantity="1")
    signup = row("报名", "R1", title="说明会", zhike=True)
    originals = [linked, opening, deposit, purchase, sale, signup]
    conflicts = [
        dict(deposit, reference=" ", amount="99"), dict(deposit, amount="20.01"),
        dict(deposit, **other), dict(purchase, reference="D2"),
        dict(purchase, quantity="2"), dict(purchase, reference="T3"),
        dict(deposit, reference="D3"), dict(signup, reference="R2"),
        dict(deposit, reference="D4", **other, external="ab-19"),
        dict(linked, openingReference="", openingTitle="", openingStatus="", openingDay=""),
        dict(linked, reference="D5", **other, external=""),
        dict(deposit, reference="D6", amount="1", status="已核实", voucher="原凭证", confirmed="1"),
        dict(linked, reference="D7", external="", openingReference="T1"),
        dict(linked, reference="D8", external="", openingTitle="平台乙"),
        dict(linked, reference="D9", external="", openingDay="2025-01-01"),
        dict(linked, reference="D10", external="", openingDay=""),
        dict(linked, reference="D11", external="", openingStatus="办理中"),
    ]

    def verify(rows, statuses):
        preview = call("mixed.preview", rows=rows)
        assert [r["status"] for r in preview["rows"]] == statuses, preview["rows"][:30]
        return preview["revision"]

    # Zhike exports omit the external transaction number retained by the old database.
    table = dict(first, kind="入金", day="2025-02-03", currency="usd", amount="15", zhike=True)
    source = dict(table, day="2025/2/3", currency="USD", amount="15.00", legacy=True, fromDatabase=True,
                  external="TEST-1", sourceId="1", reference="ZK-D-1")
    distinct = dict(source, external="TEST-2", sourceId="2", reference="ZK-D-2")
    ordinary = dict(table, zhike=False)
    numbered = dict(ordinary, external="TEST-3")
    for size in (0, 251):
        padding = [dict(ordinary, amount=str(n + 100)) for n in range(size)]
        added = ["新增"] * size
        for earlier, later in ((table, source), (source, table)):
            verify([earlier, later, *padding], ["新增", "异常", *added])
            batch = call("mixed.apply", rows=[earlier], revision=verify([earlier], ["新增"]))
            verify([later, *padding], ["异常", *added])
            direct = call("business.preview", rows=[later, *padding])
            assert direct["count"] == size and "流水号" in direct["issues"][0]["reason"]
            pending = call("mixed.apply", rows=[later], revision=verify([later], ["异常"]))
            assert pending["count"] == 0 and pending["issues"] == 1
            assert call("business.entries", kind="入金")["total"] == 1
            call("mixed.undo", batch=pending["batch"])
            if earlier is source:
                verify([distinct, *padding], ["新增", *added])
            call("mixed.undo", batch=batch["batch"])
        verify([source, distinct, *padding], ["新增", "新增", *added])
        verify([ordinary, numbered, *padding], ["新增", "新增", *added])
        verify([source, ordinary, *padding], ["新增", "异常", *added])
        verify([numbered, table, *padding], ["新增", "异常", *added])
        separate = [source, dict(table, **other), dict(table, currency="JPY"),
                    dict(table, day="2025-02-04"), dict(table, amount="15.01")]
        verify([*separate, *padding], ["新增"] * (len(separate) + size))

    # A WS export keeps the original reference and number, so an identical database
    # row remains an exact replay, regardless of the transport used to import it.
    ws_export = dict(source, fromDatabase=False, zhike=False)
    ws_batch = call("mixed.apply", rows=[ws_export], revision=verify([ws_export], ["新增"]))
    verify([dict(source, zhike=False)], ["重复"])
    call("mixed.undo", batch=ws_batch["batch"])

    # Compare against accepted rows in this file and against persisted rows, on both
    # sides of the indexed-import threshold. A changed amount is never a silent skip.
    for padding in ([], [deposit] * 251):
        checks = [*originals, *conflicts, *padding]
        expected = ["重复"] * len(originals) + ["异常"] * len(conflicts) + ["重复"] * len(padding)
        verify(originals + checks, ["新增"] * len(originals) + expected)
        revision = verify(originals, ["新增"] * len(originals))
        batch = call("mixed.apply", rows=originals, revision=revision)
        assert batch["count"] == len(originals) and batch["issues"] == 0
        verify(checks, expected)
        verify([dict(deposit, amount="20.00")], ["重复"])
        verify([dict(opening, title="平台乙")], ["异常"])
        entries = call("business.entries", export=True)["rows"]
        assert len(entries) == len(originals)
        payment, = [r for r in entries if r["openingReference"] == "O1"]
        assert payment["status"] == "待核实" and payment["confirmed_minor"] is None
        changed = [deposit, dict(deposit, amount="21"), dict(deposit, reference="D12", amount="22")]
        revision = verify(changed, ["重复", "异常", "新增"])
        result = call("mixed.apply", rows=changed, revision=revision)
        assert result["count"] == result["issues"] == 1
        assert call("business.entries")["total"] == len(originals) + 1
        call("mixed.undo", batch=result["batch"])
        call("mixed.undo", batch=batch["batch"])
        assert call("business.entries")["total"] == 0

    # Deposits arriving in later batches depend on the original opening. Undo in reverse.
    for state in ("待办理", "办理中", "已开户"):
        first_batch = [dict(opening, status=state)]
        later = [dict(linked, openingStatus=state)]
        a = call("mixed.apply", rows=first_batch, revision=verify(first_batch, ["新增"]))
        b = call("mixed.apply", rows=later, revision=verify(later, ["新增"]))
        call("mixed.undo", batch=a["batch"], expect_error="先撤销更新的业务")
        call("mixed.undo", batch=b["batch"])
        call("mixed.undo", batch=a["batch"])

    # A cancelled opening cannot be reused for a new old-database deposit.
    cancelled = dict(opening, status="已取消", reason="取消")
    revision = verify([cancelled], ["新增"])
    call("mixed.apply", rows=[cancelled], revision=revision)
    for size in (1, 251):
        verify([dict(linked, openingStatus="已取消")] * size, ["异常"] * size)

    # Plain spreadsheet rows retain the existing permissive reference and dedup rules.
    plain = dict(deposit, fromDatabase=False, reference="")
    verify([plain, plain], ["新增", "重复"])

    # Reimporting an old pending row must never reset a manually verified deposit.
    call("mixed.apply", rows=[deposit], revision=verify([deposit], ["新增"]))
    saved, = call("business.entries", kind="入金")["rows"]
    call("business.save", id=saved["id"], version=saved["version"], customer=saved["customer"],
         kind="入金", day=deposit["day"], amount="20", currency="USD", confirmed="20", status="已核实", voucher="凭证")
    verify([deposit], ["异常"])
    assert call("business.entries", kind="入金")["rows"][0]["confirmed_minor"] == 2000


if __name__ == "__main__":
    with TemporaryDirectory() as home, workspace(home, create=True) as call:
        check(call)
    print("Ledger replay, owner/content conflicts, linked openings and rollback passed.")
