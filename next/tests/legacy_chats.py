"""Private conversation migration from disposable WS V31 and Zhike 6.1 databases."""
from base64 import b64decode, b64encode
from hashlib import sha256
from pathlib import Path
from shutil import which
from tempfile import TemporaryDirectory

from playwright.sync_api import expect, sync_playwright

from capture import PASSWORD, workspace
from desktop import connect, shots
from legacy_chats_fixture import WS_MEDIA, make_ws, make_zhike
from legacy_database import PASSPHRASE, PHONE, upload

UNKNOWN = "+12025550109"


def digest(path):
    return sha256(path.read_bytes()).hexdigest().upper()


def inspect(call, path, **options):
    ws = path.suffix == ".wsbackup"
    token = upload(call, path, "ws" if ws else "zhike", domain="chats")
    credentials = dict(password=PASSPHRASE, digest=digest(path)) if ws else {}
    info = call("legacy.inspect", token=token, **credentials, **options)
    assert (info["scope"], info["pageSize"], info["digest"]) == ("私聊文字", 200, digest(path))
    assert info["version"] == (31 if ws else 34)
    return token


def bind(call, code):
    return call("maintenance.account", operation="bind", code=code, role="assistant",
                binding=f"合成-{code}", scope="all")["generation"]


def check_sources(ws, zhike):
    with TemporaryDirectory() as home, workspace(home, create=True) as call, workspace(home) as peer:
        source = dict(account="A", generation=bind(call, "A"), token=inspect(call, ws))
        other = bind(call, "B")
        call("assistant.authorize", account="B", archive=True)
        call("legacy.conversations", **source, expect_error="归档")
        call("assistant.authorize", account="A", archive=True)
        peer("legacy.conversations", **source, expect_error="重新")
        call("legacy.scope", token=source["token"], scope="客户", expect_error="独立")
        call("legacy.scope", token=source["token"], scope="手机号登记", expect_error="独立")
        call("legacy.conversations", **dict(source, generation=0), expect_error="重新")

        for path, sender, prefix in ((ws, "普通 A", "旧 WS "), (zhike, "assist-1", "知客")):
            if path == zhike:
                source["token"] = inspect(call, path)
            catalog = call("legacy.conversations", **source)
            assert catalog["total"] == 2 and "来信" not in str(catalog)
            assert {(r["account"], r["phone"], r["count"]) for r in catalog["rows"]} == {
                (sender, PHONE, 3), (sender, UNKNOWN, 1)}
            row, = call("legacy.conversations", **source, search=PHONE)["rows"]
            page = dict(source, chatId=row["id"], offset=0)

            def preview():
                return call("legacy.chatPreview", **page)

            def save(plan, confirmed=True, skip=(), expect_error=""):
                return call("legacy.chatApply", token=source["token"], ticket=plan["ticket"],
                            privateConfirmed=confirmed, skip=skip, expect_error=expect_error)

            first = preview()
            assert (first["ready"], first["invalid"], first["duplicate"]) == (2, 1, 0)
            assert "不应迁入" not in str(first) and "不应迁入" not in str(catalog)
            items = [(r["direction"], r["body"]) for r in first["rows"] if r["status"] == "可导入"]
            assert items == [("来信", prefix+"来信"), ("回复", prefix+"回复")]
            save(first, confirmed=False, expect_error="确认")
            stale = preview()
            peer("assistant.authorize", account="A", archive=False)
            save(stale, expect_error="归档")
            peer("assistant.authorize", account="A", archive=True)
            stale = preview()
            peer("assistant.authorize", account="A", archive=False)
            peer("assistant.authorize", account="A", archive=True)
            save(stale, expect_error="重新")
            if path == ws:
                pending = preview()
                assert not pending["destination"]["id"]
                peer("customers.save", phone=PHONE, name="刚刚建档")
                save(pending, expect_error="重新")
            plan = preview()
            assert plan["destination"]["name"] == "刚刚建档"
            # Two windows preview first. The first commit determines the destination.
            concurrent = dict(account="B", generation=other, token=inspect(peer, path))
            second = peer("legacy.chatPreview", **concurrent, chatId=row["id"])
            assert second["ready"] == 2
            reply = next(i for i, r in enumerate(plan["rows"]) if r["direction"] == "回复")
            # A delayed directory search must not replace or invalidate the reviewed page.
            other_chat, = call("legacy.conversations", **source, search=UNKNOWN)["rows"]
            assert other_chat["id"] != row["id"]
            partial = save(plan, skip=[reply])
            assert (partial["linked"], partial["skipped"]) == (1, 2)
            peer("legacy.chatApply", token=concurrent["token"], ticket=second["ticket"],
                 privateConfirmed=True, expect_error="另一位助理")
            save(plan, expect_error="重新")
            again = preview()
            assert (again["ready"], again["duplicate"], again["invalid"]) == (1, 1, 1)
            assert save(again)["linked"] == 1
            assert preview()["duplicate"] == 2
            call("legacy.chatPreview", **dict(page, account="B", generation=other), expect_error="另一位助理")
        assert call("assistant.pending", all=True)["total"] == 4
        call("legacy.cancel", token=source["token"])
        call("legacy.conversations", **source, expect_error="重新")

        def reopen(path):
            source["token"] = inspect(call, path)
            chat, = call("legacy.conversations", **source, search=PHONE)["rows"]
            return call("legacy.chatPreview", **source, chatId=chat["id"])

        # A new backup digest must not make a changed message look like a new one.
        altered = Path(home) / "again.wsbackup"
        make_ws(altered, PASSPHRASE, """
            UPDATE message SET body='修改原文' WHERE source_id='WS-CHAT/in';
            INSERT INTO message(account,source_id,phone,body,at,direction)
                VALUES('普通 A','WS-CHAT/false_12025550103@g.us_G','+12025550101','群聊不应迁入','2025-02-03T09:20:05Z','收件');
        """)
        conflict = reopen(altered)
        assert (conflict["ready"], conflict["duplicate"], conflict["invalid"]) == (0, 1, 3)
        assert "原消息编号相同" in str(conflict) and "不应迁入" not in str(conflict)
        wrong = Path(home) / "direction.sqlite"
        make_zhike(wrong, "UPDATE ws_messages SET direction='send' WHERE id='m0';")
        blocked = reopen(wrong)
        assert "知客来信" not in str(blocked) and "方向不明确" in str(blocked)

        # Zhike can repair sender direction and external IDs while keeping the original row IDs.
        repaired = Path(home) / "repaired.sqlite"
        make_zhike(repaired, """
            UPDATE ws_messages SET direction='send',external_id='true_12025550101@c.us_XX' WHERE id='m0';
            UPDATE ws_messages SET external_id='true_12025550101@c.us_YY' WHERE id='m1';
        """)
        plan = reopen(repaired)
        assert (plan["ready"], plan["duplicate"], plan["invalid"]) == (0, 1, 2)
        assert "原消息编号相同" in plan["rows"][0]["reason"]
        assert plan["rows"][1]["status"] == "重复"

        # A direct conversation is not proof that every embedded message is private.
        mixed = Path(home) / "mixed.sqlite"
        make_zhike(mixed, """
            WITH cases(id,external,meta) AS (VALUES
                ('group','true_12025550103@g.us_1','{}'),
                ('lid','true_12025550101@lid_2','{}'),
                ('other','TRUE_12025550109@c.us_3','{}'),
                ('direction','false_12025550101@s.whatsapp.net_4','{}'),
                ('missing','true_12025550101@c.us_','{}'),
                ('bare','opaque','{"directionSource":"data-id-outgoing"}'),
                ('nested','true_12025550101@c.us_5','{"remoteJid":"12025550103@g.us"}'),
                ('broadcast','true_12025550101@c.us_8','{"chatId":"status@broadcast"}'),
                ('conflict','true_12025550101@c.us_6','{"canonicalExternalMessageId":"true_12025550109@c.us_6"}'))
            INSERT INTO ws_messages(id,account_id,conversation_id,external_id,direction,original_text,data_json,created_at)
            SELECT c.id,m.account_id,m.conversation_id,c.external,'send','不应迁入',json_patch(m.data_json,c.meta),m.created_at
            FROM cases c JOIN ws_messages m ON m.id='m1';
            UPDATE ws_messages SET external_id='true_12025550101:2@s.whatsapp.net_7' WHERE id='m1';
        """)
        plan = reopen(mixed)
        assert plan["ready"] == 0 and plan["duplicate"] == 2 and "不应迁入" not in str(plan)

        # A changed spelling cannot detach an already imported thread from its owner.
        renumbered = Path(home) / "renumbered.sqlite"
        make_zhike(renumbered, "UPDATE ws_conversations SET external_id='12025550101' WHERE id='C1';")
        source["token"] = inspect(call, renumbered)
        row, = call("legacy.conversations", **source, search=PHONE[1:])["rows"]
        call("legacy.chatPreview", **source, chatId=row["id"], expect_error="原号码已变化")
        call("legacy.chatPreview", **dict(source, account="B", generation=other), chatId=row["id"],
             expect_error="另一位助理")

        aliases = Path(home) / "aliases.sqlite"
        make_zhike(aliases, """
            INSERT INTO ws_conversations(id,account_id,external_id,data_json)
                VALUES('alias','assist-1','12025550101','{"conversationType":"direct"}');
            UPDATE ws_conversations SET data_json='{"chatId":"12345@newsletter"}' WHERE id='C9';
        """)
        source["token"] = inspect(call, aliases)
        assert not call("legacy.conversations", **source)["rows"]
        assert call("assistant.pending", all=True)["total"] == 4


def verify_files(call):
    linked = call("assistant.pending", account="A", phone=PHONE, all=True)["rows"]
    thread = linked[0]["threadId"]
    customer = next(c for c in call("workspace.snapshot")["contacts"] if c["threadId"] == thread)
    assert not customer["unreadMessages"]
    target = dict(threadId=thread, account="A", customerId=customer["id"])
    files = call("assistant.history", threadId=thread, kind="file")["rows"]
    assert {f["filename"]: f["text"] for f in files} == {"回执.txt": "附件说明", "答复.ogg": "[附件]"}
    for item in files:
        saved = call("assistant.file", **target, id=item["id"])
        assert b64decode(saved["data"]) == {"回执.txt": b"synthetic-secret", "答复.ogg": b"OggS-test"}[item["filename"]]
    return target, [f["id"] for f in files]


def check_media(ws, zhike):
    with TemporaryDirectory() as home, workspace(home, create=True) as call:
        identity = dict(account="A", generation=bind(call, "A"))
        call("assistant.authorize", account="A", archive=True)
        call("customers.save", phone=PHONE, name="附件客户")
        call("legacy.inspect", token=upload(call, ws, "ws", domain="chats"), includeMedia=True,
             **identity, password=PASSPHRASE, digest=digest(ws), expect_error="授权")
        call("assistant.authorize", account="A", archive=True, media=True)
        call("legacy.inspect", token=upload(call, zhike, "zhike", domain="chats"), includeMedia=True,
             **identity, expect_error="旧 WS")

        def preview(phone=PHONE):
            row, = call("legacy.conversations", token=token, **identity, search=phone)["rows"]
            return call("legacy.chatPreview", token=token, **identity, chatId=row["id"])

        def save(plan, **options):
            return call("legacy.chatApply", token=token, ticket=plan["ticket"], privateConfirmed=True, **options)

        token = inspect(call, ws)
        assert len(preview()["rows"]) == 3
        token = inspect(call, ws, **identity, includeMedia=True)
        other = dict(account="B", generation=bind(call, "B"), token=token)
        call("assistant.authorize", account="B", archive=True, media=True)
        call("legacy.conversations", **other, expect_error="重新")
        call("legacy.chatPreview", **other, chatId=1, expect_error="重新")
        pending = preview(UNKNOWN)
        assert pending["invalid"] == pending["ready"] == 1 and "不应迁入" not in str(pending)
        assert save(pending)["pending"] == call("assistant.pending")["total"] == 1
        plan = preview()
        assert (plan["ready"], plan["invalid"]) == (4, 2)
        assert "不应迁入" not in str(plan) and "synthetic-secret" not in str(plan)
        assert b64encode(b"synthetic-secret").decode() not in str(plan)
        assert [(r["direction"], r["filename"], r["size"]) for r in plan["rows"] if r["filename"]] == [
            ("来信", "回执.txt", 16), ("回复", "答复.ogg", 9)]
        call("assistant.authorize", account="A", archive=True, media=False)
        save(plan, expect_error="附件")
        call("assistant.authorize", account="A", archive=True, media=True)
        save(plan, expect_error="重新")
        stale = preview()
        call("assistant.authorize", account="A", archive=True, media=False)
        call("assistant.authorize", account="A", archive=True, media=True)
        save(stale, expect_error="重新")
        assert save(preview())["linked"] == 4
        assert preview()["duplicate"] == 4
        changed = Path(home) / "altered.wsbackup"
        make_ws(changed, PASSPHRASE, WS_MEDIA + """
            UPDATE private_media SET payload=CAST('synthetic-change' AS BLOB) WHERE name='回执.txt';
        """)
        token = inspect(call, changed, **identity, includeMedia=True)
        conflict = preview()
        assert (conflict["ready"], conflict["duplicate"], conflict["invalid"]) == (0, 3, 3)
        assert "原消息编号相同" in str(conflict) and not save(conflict)["linked"]
        target, ids = verify_files(call)
        call("assistant.message", **target, op="delete", ids=ids)
        cleared = preview()
        assert "已清理" in str(cleared) and "回执.txt" not in str(cleared) and "附件说明" not in str(cleared)
        assert not save(cleared)["linked"]


def check_pages(path):
    make_ws(path, PASSPHRASE, """
        WITH RECURSIVE seq(n) AS (SELECT 1 UNION ALL SELECT n+1 FROM seq WHERE n<201)
        INSERT INTO message(account,source_id,phone,body,at,direction)
        SELECT '普通 A','WS-CHAT/page-'||n,'+12025550109','分页 '||n,'2025-02-03T10:00:00Z','收件' FROM seq;
    """)
    with TemporaryDirectory() as home, workspace(home, create=True) as call:
        source = dict(account="A", generation=bind(call, "A"), token=inspect(call, path))
        call("assistant.authorize", account="A", archive=True)
        row, = call("legacy.conversations", **source, search=UNKNOWN)["rows"]
        assert row["count"] == 202
        first, last = [call("legacy.chatPreview", **source, chatId=row["id"], offset=offset)
                       for offset in (0, 200)]
        assert (first["ready"], last["ready"]) == (200, 2)
        assert {r["body"] for r in first["rows"]}.isdisjoint(r["body"] for r in last["rows"])
        call("legacy.chatApply", token=source["token"], ticket=first["ticket"],
             privateConfirmed=True, skip=[], expect_error="重新")
        last = call("legacy.chatPreview", **source, chatId=row["id"], offset=200)
        result = call("legacy.chatApply", token=source["token"], ticket=last["ticket"],
                      privateConfirmed=True, skip=[])
        assert result["pending"] == call("assistant.pending")["total"] == 2
        assert not call("customers.list")["total"]


def verify(call, registry):
    assert call("registry.list") == registry
    assert call("customers.list")["total"] == 1 and call("business.entries")["total"] == 0
    assert call("assistant.pending", all=True)["total"] == 209  # 6 linked, 202 + 1 unlinked
    verify_files(call)
    for account, prefix in (("A", "旧 WS "), ("B", "知客")):
        waiting, = call("assistant.pending", account=account, phone=UNKNOWN, text="待关联")["rows"]
        assert (waiting["phone"], waiting["body"]) == (UNKNOWN, prefix+"待关联")
        linked = call("assistant.pending", account=account, phone=PHONE, all=True)["rows"]
        assert len(linked) == (4 if account == "A" else 2) and linked[0]["threadId"] != 0
        thread = call("workspace.thread", threadId=linked[0]["threadId"])
        assert [(m["text"], m["outgoing"]) for m in thread["messages"][:2]] == [
            (prefix+"来信", False), (prefix+"回复", True)]
    assert all(not c["unreadMessages"] for c in call("workspace.snapshot")["contacts"])
    # A new profile must not release another assistant's revoked archive.
    call("assistant.authorize", account="B", archive=False)
    call("customers.save", phone=UNKNOWN, name="后续建档")
    waiting, = call("assistant.pending")["rows"]
    assert waiting["account"] == "B" and waiting["phone"] == UNKNOWN
    assert call("registry.list") == registry


def desktop(context, home, ws, zhike, pages):
    page, proc, errors = connect(context, home)
    page.set_default_timeout(20000)
    panel = page.locator("[data-screen=enrich]")
    dialog = page.locator("dialog[open]").last
    approval = dialog.get_by_label("我已核对原助理、对方号码和消息方向")

    def click(label, scope=dialog):
        scope.get_by_role("button", name=label, exact=True).click()

    def load(path, account, media=False):
        panel.get_by_label("原助理账号").select_option(account)
        click("迁移旧库私聊", panel)
        dialog.locator(".crm-legacy-db input[type=file]").set_input_files(path)
        option = dialog.get_by_label("同时读取旧 WS 私聊附件")
        if path.suffix == ".wsbackup":
            expect(option).not_to_be_checked()
            if account == "B":
                expect(option).to_be_disabled()
                click("关闭")
                return
            if media:
                option.check()
            dialog.get_by_label("换机口令", exact=True).fill(PASSPHRASE)
            dialog.get_by_label("来源 SHA-256", exact=True).fill(digest(path))
        else:
            expect(option).to_have_count(0)
        click("核对资料库")

    def preview(phone):
        click("预览私聊", dialog.get_by_role("row").filter(has_text=phone))

    def save(linked, pending):
        button = dialog.get_by_role("button", name=f"确认导入 {linked+pending} 条", exact=True)
        expect(button).to_be_disabled()
        expect(dialog.get_by_label("写入前备份工作区")).to_be_checked()
        expect(approval).not_to_be_checked()
        approval.check()
        button.click()
        expect(dialog).to_contain_text(f"已关联 {linked} 条，待关联 {pending} 条")

    try:
        page.locator(".entry input[name=password]").fill(PASSWORD)
        click("解锁并进入", page)
        click("更多模块", page)
        page.locator("[data-launch=enrich]").click()
        click("导入私聊", panel)
        load(ws, "B")
        for path, account, text in ((ws, "A", "旧 WS 来信"), (zhike, "B", "知客来信")):
            load(path, account)
            preview(PHONE)
            expect(dialog).to_contain_text(text)
            expect(dialog).to_contain_text("合成客户")
            expect(dialog).not_to_contain_text("不应迁入")
            if path == ws:
                expect(dialog).not_to_contain_text("回执.txt")
                for width in (390, 1280):
                    page.set_viewport_size({"width": width, "height": 760})
                    assert dialog.evaluate("e=>e.scrollWidth<=e.clientWidth")
                    if shots:
                        page.screenshot(path=shots / f"legacy-chat-{width}.png")
                selected = dialog.get_by_label("导入", exact=True).first
                backup = dialog.get_by_label("写入前备份工作区")
                selected.uncheck()
                backup.uncheck()
                approval.check()
                click("重新核对")
                expect(approval).not_to_be_checked()
                expect(selected).not_to_be_checked()
                expect(backup).not_to_be_checked()
                expect(dialog.get_by_role("button", name="确认导入 1 条")).to_be_disabled()
                click("返回会话")
                preview(PHONE)
            save(2, 0)
            preview(PHONE)
            expect(dialog.get_by_role("button", name="确认导入 0 条")).to_be_disabled()
            expect(dialog).to_contain_text("重复")
            click("返回会话")
            preview(UNKNOWN)
            save(0, 1)
            click("关闭")

        load(ws, "A", media=True)
        preview(PHONE)
        expect(dialog).to_contain_text("附件 · 回执.txt · 1 KiB")
        expect(dialog).to_contain_text("附件 · 答复.ogg")
        expect(dialog).not_to_contain_text("不应迁入")
        for width in (390, 1280):
            page.set_viewport_size({"width": width, "height": 760})
            assert dialog.evaluate("e=>e.scrollWidth<=e.clientWidth")
            if shots:
                page.screenshot(path=shots / f"legacy-media-{width}.png")
        save(2, 0)
        click("关闭")

        # Reopening a longer copy after saving its first page must still allow reaching page two.
        load(pages, "A")
        preview(UNKNOWN)
        expect(dialog).to_contain_text("重复 1")
        save(0, 199)
        click("关闭")
        load(pages, "A")
        preview(UNKNOWN)
        expect(dialog).to_contain_text("重复 200")
        dialog.get_by_label("选择批次").select_option("200")
        expect(dialog).to_contain_text("分页 201")
        save(0, 2)
        click("关闭")
        assert not errors, errors
    except Exception:
        if shots:
            page.screenshot(path=shots / "legacy-chat-failed.png")
        print(errors, page.locator("body").inner_text()[-1200:])
        raise
    finally:
        page.close()
        proc.stdin.close()
        proc.wait(timeout=15)


if __name__ == "__main__":
    expect.set_options(timeout=20000)
    with TemporaryDirectory() as sources, TemporaryDirectory() as home, sync_playwright() as pw:
        ws = Path(sources) / "messages.wsbackup"
        zhike = Path(sources) / "workspace.sqlite"
        original = make_ws(ws, PASSPHRASE, WS_MEDIA)
        make_zhike(zhike)
        checksum = digest(zhike)
        check_sources(ws, zhike)
        check_media(ws, zhike)
        pages = Path(sources) / "pages.wsbackup"
        check_pages(pages)
        with workspace(home, create=True) as call:
            for code in ("A", "B"):
                bind(call, code)
                call("assistant.authorize", account=code, archive=True, media=code == "A")
            call("customers.save", phone=PHONE, name="合成客户")
            call("registry.save", row=dict(phone=UNKNOWN, device="独立登记", slot="003"))
            registry = call("registry.list")
        browser = pw.chromium.launch(executable_path=which("chromium"))
        desktop(browser.new_context(offline=True, viewport={"width": 1280, "height": 760}), home, ws, zhike, pages)
        browser.close()
        with workspace(home) as call:
            verify(call, registry)
            assert len(call("maintenance.backups")["rows"]) == 7
        assert digest(ws) == original and digest(zhike) == checksum
        print("WS and Zhike text, WS attachments, approval, identity, paging, replay and encrypted restart passed.")
