"""Read-only WAHA attachment, receipt and one-contact checks in a disposable database."""
from base64 import b64decode, b64encode
from hashlib import sha256
import json
from tempfile import TemporaryDirectory
from time import monotonic, sleep
from urllib.parse import parse_qs, unquote, urlsplit

from capture import group_customer, workspace
from device import (Handler, server, grant, account, probe, poll, rejected, message, solid_png,
                    jid, CHATS, CONTACT, OTHER, SELF, SESSION)
from online_sync import status


class Files(Handler):
    def do_GET(self):
        mock = self.server
        path = unquote(urlsplit(self.path).path)
        query = parse_qs(urlsplit(self.path).query)
        if path not in mock.files and path not in mock.details and not path.startswith("/api/contacts"):
            return super().do_GET()
        mock.fetches.append(path)
        assert self.headers["Host"] == f"127.0.0.1:{mock.port}"
        assert self.headers["X-Api-Key"] == "test"
        if path in mock.files:
            assert not query
            data = mock.files[path]
        elif path in mock.details:
            assert query == {"downloadMedia": ["true"]}
            data = json.dumps(mock.details[path]).encode()
        else:
            assert query == {"session": ["default"], "contactId": [jid(CONTACT)]}
            data = json.dumps({"/api/contacts": mock.card,
                               "/api/contacts/profile-picture": {"profilePictureURL": mock.avatar}}[path]).encode()
            if path.endswith("profile-picture") and getattr(mock, "switch", False):
                mock.phone = OTHER
        self.send_response(200)
        self.send_header("Content-Length", str(len(data) if data is not None else 8388609))
        self.end_headers()
        if data:
            self.wfile.write(data)


def fixture(mock):
    mock.RequestHandlerClass = Files
    mock.fetches, mock.files, mock.details = [], {}, {}
    mock.messages = {jid(CONTACT): [], jid(OTHER): []}
    mock.card = {"id": jid(CONTACT), "number": CONTACT[1:], "name": "通讯录名", "pushname": "昵称"}
    mock.avatar = "data:image/png;base64," + solid_png()

    def add(key, filename="hello.txt", data=b"hello", mime="text/plain", peer=CONTACT, caption="", **flags):
        row = message(peer, key, caption)
        path = "/api/files/default/" + row["id"] + "." + filename.split(".")[-1]
        media = dict(url=f"http://localhost:{mock.port}" + path, mimetype=mime, filename=filename)
        row.update(media=media, type="document", hasMedia=True, **flags)
        mock.files[path] = data
        mock.messages[jid(peer)].append(row)
        return row

    first = add("TEXT", "../回执.txt", caption="附件说明")
    first["_data"] = dict(filehash=b64encode(sha256(b"hello").digest()).decode())
    mock.details[f"{CHATS}/{jid(CONTACT)}/messages/{first['id']}"] = first.copy()
    first["body"] = ""  # The file detail supplies the caption, including on the later cached replay.
    first["media"] = {**first["media"], "url": None}
    add("PHOTO", "产品.png", b64decode(solid_png()), "image/png", _data={"caption": "图注"})
    add("VOICE", "语音.ogg", b"OggS-test", "audio/ogg; codecs=opus")
    add("VIDEO", "演示.mp4", b"\0\0\0\x14ftypisom", "video/mp4",
        _data={"message": {"videoMessage": {"caption": "演示视频"}}})["type"] = "video"
    add("ONCEVIDEO", "仅一次.mp4", b"\0\0\0\x14ftypisom", "video/mp4",
        _data=dict(message=dict(videoMessage=dict(viewOnce=True))))["type"] = "video"
    add("WRONG", "内容.png", b"not png", "image/png")
    add("OVERSIZE", data=None)
    add("ONCE", viewOnce=True)
    add("ONCEV2", _data=dict(message=dict(viewOnceMessageV2={})))
    add("HASH", _data=dict(filehash="wrong"))
    add("EXTERNAL")["media"]["url"] = "https://invalid.invalid/never"
    add("MIXED")["media"]["url"] = f"http://localhost:{mock.port}/api/files/default/OTHER.txt"
    add("UNLINKED", peer=OTHER)
    sent = dict(message(CONTACT, "SENT", "合成回执", True), ack=1)
    mock.messages[jid(CONTACT)].append(sent)
    return sent


def read_card(call, **fields):
    response = call("device.contact", confirm=True, **fields)
    deadline = monotonic() + 5
    while "ticket" in response:
        assert monotonic() < deadline
        sleep(.02)
        response = call("device.contactPoll", **response)
    return response


def media_receipts():
    with TemporaryDirectory() as home, workspace(home, create=True) as call, server() as mock:
        fixture(mock)
        account(call)
        call("customers.save", name="合成客户", phone=CONTACT)
        mock.chats = [dict(id=jid(CONTACT))]
        sent = dict(message(CONTACT, "OUT", "附件", True), hasMedia=True, type="document", ack=1)
        rows = [sent, dict(sent, id=sent["id"]+"wrong")]
        mock.messages = {jid(CONTACT): rows}
        path = "/api/files/default/" + sent["id"] + ".txt"
        mock.files[path] = b"verified"
        item = dict(sent, ack=2, media=dict(url=f"http://localhost:{mock.port}"+path, filename="out.txt", mimetype="text/plain"))
        detail = f"{CHATS}/{jid(CONTACT)}/messages/{sent['id']}"
        mock.details = {detail: item, detail+"wrong": item}

        def receive(media):
            call("assistant.authorize", account="A", archive=True, media=media)
            ticket, _ = probe(call, mock, grant(call))
            call("device.start", ticket=ticket, scope="single", peer=CONTACT, media=media, confirm=True)
            return poll(call, ticket)

        # Listing with downloadMedia=false can omit even the metadata. Fetch only an authorized exact match.
        assert receive(True)["linked"] == 1
        assert mock.fetches == [detail, path, detail+"wrong"], mock.fetches
        contact, = call("workspace.snapshot")["contacts"]
        assert contact["delivery"] == "已送达"
        thread = contact["threadId"]
        saved = call("assistant.file", threadId=thread, id=contact["lastId"])
        assert saved["filename"] == "out.txt" and b64decode(saved["data"]) == b"verified"

        # Even if a file is removed, its exact message detail may carry a newer receipt.
        media = item.pop("media")
        item["ack"] = 3
        assert not receive(True)["linked"]
        assert call("workspace.snapshot")["contacts"][0]["delivery"] == "已读"
        item["media"] = media

        # A text-only replay can update an existing delivery without saving a caption or an unknown file.
        mock.fetches.clear()
        sent.update(ack=3, body="不保存新标题")
        rows.append(dict(message(CONTACT, "HIDDEN", "未授权照片标题"),
                         _data=dict(message=dict(ephemeralMessage=dict(message=dict(imageMessage={}))))))
        assert not receive(False)["linked"]
        assert not mock.fetches and call("assistant.pending", all=True)["total"] == 1
        assert call("workspace.receipts", threadId=thread)["receipts"] == {str(contact["lastId"]): "已读"}
        assert call("workspace.snapshot")["contacts"][0]["preview"] == "附件"
        rows.insert(1, message(CONTACT, "LATE", "同秒较早的来信"))
        assert receive(False)["linked"] == 1
        assert call("workspace.snapshot")["contacts"][0]["lastId"] == contact["lastId"]

        # A later page may move the same caption into the document envelope.
        # Losing it would cause a duplicate-body conflict, rolling back the new message.
        sent.update(body="", _data={"message": {"documentWithCaptionMessage": {
            "message": {"documentMessage": {"caption": "附件"}}}}})
        item.update(body="", ack=1)
        rows.insert(0, message(CONTACT, "NEW", "新的来信", stamp=sent["timestamp"]+1))
        assert receive(True)["linked"] == 1
        history = call("workspace.thread", threadId=thread)["messages"]
        assert {r["text"] for r in history} == {"附件", "同秒较早的来信", "新的来信"}
        assert history[-1]["text"] == "新的来信" and next(r for r in history if r["outgoing"])["delivery"] == "已读"

        # Never combine a real but different caption with these bytes.
        mock.fetches.clear()
        item["body"] = "另一条消息"
        assert not receive(True)["linked"] and path not in mock.fetches

        # A fresh connection has no file cache. Both responses may now omit the saved caption.
        sent.pop("_data")
        item["body"] = ""
        rows.insert(0, message(CONTACT, "RESTART", "重连后的来信", stamp=sent["timestamp"]+2))
        assert receive(True)["linked"] == 1
        history = call("workspace.thread", threadId=thread)["messages"]
        assert [r["text"] for r in history if r["filename"]] == ["附件"]
        assert history[-1]["text"] == "重连后的来信"


def media_after_join():
    # A photo on page two stays with the pending number until the CRM matches it.
    with TemporaryDirectory() as home, workspace(home, create=True) as call, server() as mock:
        fixture(mock)
        account(call)
        call("assistant.authorize", account="A", archive=True, media=True)
        peer = jid(CONTACT)
        photo = next(row for row in mock.messages[peer] if row["id"].endswith("_PHOTO"))
        mock.chats = [dict(id=peer)]
        mock.messages = {peer: [message(CONTACT, "NEW", "新消息", stamp=1730000002),
                                message(CONTACT, "PREV", "上一条", stamp=1730000001), photo]}
        ticket, _ = probe(call, mock, grant(call))
        call("device.start", ticket=ticket, scope="all", media=True, confirm=True, background=True, interval=5)
        assert status(call, "A", "waiting", 1)["pending"] == 3
        assert call("workspace.snapshot")["customerCount"] == 0
        assert mock.fetches == [urlsplit(photo["media"]["url"]).path]
        group_customer(call, "群成员", CONTACT)
        call("device.now", ticket=ticket)
        assert status(call, "A", "waiting", 2)["linked"] == 0, mock.fetches
        assert mock.fetches == [urlsplit(photo["media"]["url"]).path]
        contact, = call("workspace.snapshot")["contacts"]
        rows = call("workspace.thread", threadId=contact["threadId"])["messages"]
        assert [r["text"] for r in rows] == ["图注", "上一条", "新消息"] and rows[0]["filename"] == "产品.png"
        saved = call("assistant.file", threadId=contact["threadId"], id=rows[0]["id"])
        assert b64decode(saved["data"]) == b64decode(solid_png())


def withheld_media():
    with TemporaryDirectory() as home, workspace(home, create=True) as call, server() as mock:
        fixture(mock)
        account(call)
        call("assistant.authorize", account="A", archive=True, media=True)
        # A missing exact match can mean the number is archived or stored under a different spelling.
        old = call("customers.save", name="回收站客户", phone=CONTACT)
        call("customers.archive", id=old["id"], version=1, reason="已归档")
        call("customers.save", name="同号待核实", phone=OTHER[1:])
        ticket, _ = probe(call, mock, grant(call))
        call("device.start", ticket=ticket, scope="all", media=True, confirm=True)
        assert poll(call, ticket)["pending"] == 1
        assert not mock.fetches


def main():
    with TemporaryDirectory() as home, workspace(home, create=True) as call, server() as mock:
        sent = fixture(mock)
        account(call)
        call("customers.save", name="合成客户", phone=CONTACT)
        call("registry.save", row=dict(phone=OTHER, device="独立登记", slot="001"))
        registry = call("registry.list")

        def receive(media, background=False):
            ticket, _ = probe(call, mock, grant(call))
            call("device.start", ticket=ticket, scope="all", media=media, background=background, confirm=True)
            return poll(call, ticket)

        rejected(lambda: receive(True), "授权")
        call("assistant.authorize", account="A", archive=True, media=True)
        assert receive(False)["linked"] == 1 and not mock.fetches
        # A revoke followed by a new grant cannot make an in-flight page valid again.
        ticket, _ = probe(call, mock, grant(call))
        mock.pause_on = f"{CHATS}/{jid(CONTACT)}/messages"
        call("device.start", ticket=ticket, scope="single", peer=CONTACT, media=True, confirm=True)
        assert mock.blocked.wait(8)
        try:
            call("assistant.authorize", account="A", archive=True, media=False)
            call("assistant.authorize", account="A", archive=True, media=True)
            rejected(lambda: poll(call, ticket), "授权")
        finally:
            mock.release.set()
        assert call("assistant.pending", account="A", all=True)["total"] == 1
        mock.fetches.clear()
        sent.update(ack=3, ackName="READ")
        result = receive(True)
        assert (result["linked"], result["pending"], result["duplicate"]) == (4, 1, 1), result
        assert len(mock.fetches) == 9 and sum("UNLINKED" in path for path in mock.fetches) == 1, mock.fetches
        assert all(not any(key in path for key in ("EXTERNAL", "ONCE", "MIXED")) for path in mock.fetches)
        thread = call("assistant.pending", account="A", phone=CONTACT, all=True)["rows"][0]["threadId"]
        customer = next(c for c in call("workspace.snapshot", threadId=thread)["contacts"] if c["threadId"] == thread)
        target = dict(account="A", customerId=customer["id"], threadId=thread)
        card = dict(target, version=customer["version"], peer=CONTACT)
        files = call("assistant.history", threadId=thread, kind="file")["rows"]
        assert {f["filename"]: f["text"] for f in files} == {
            "回执.txt": "附件说明", "产品.png": "图注", "语音.ogg": "[附件]", "演示.mp4": "演示视频"}
        for item in files:
            saved = call("assistant.file", **target, id=item["id"])
            assert b64decode(saved["data"]) == {"产品.png": b64decode(solid_png()), "语音.ogg": b"OggS-test",
                                               "演示.mp4": b"\0\0\0\x14ftypisom", "回执.txt": b"hello"}[item["filename"]]
        sent.update(ack=2, ackName="DEVICE")
        replay = receive(True, background=True)
        assert replay["phase"] == "waiting" and replay["linked"] == 0
        assert list(call("workspace.receipts", threadId=thread)["receipts"].values()) == ["已读"]
        assert call("registry.list") == registry
        assert call("assistant.history", threadId=thread, kind="file")["total"] == 4

        mock.fetches.clear()
        call("device.now", ticket=replay["ticket"])
        deadline = monotonic() + 15
        while True:
            latest = poll(call, replay["ticket"])
            if latest["rounds"] > replay["rounds"]:
                break
            assert monotonic() < deadline
            sleep(.05)
        assert not any("PHOTO" in path or "TEXT" in path for path in mock.fetches), mock.fetches

        call("device.contact", **card, expect_error="确认")
        rejected(lambda: read_card(call, **{**card, "peer": OTHER}), "核对")
        mock.fetches.clear()
        assert read_card(call, **card)["name"] == "通讯录名" and mock.fetches == ["/api/contacts"]
        assert read_card(call, **card, photo=True)["photo"] == mock.avatar
        thumb = dict(card, photo=True, thumbnail=True, connection=latest["ticket"], approval=latest["approval"])
        mock.fetches.clear()
        for altered in (dict(connection="old"), dict(approval=-1), dict(photo=False)):
            call("device.contact", confirm=True, **(thumb | altered), expect_error="授权")
        assert not mock.fetches
        before = mock.requests.count(SESSION)
        assert read_card(call, **thumb)["photo"] == mock.avatar
        assert mock.requests.count(SESSION) == before + 2
        assert mock.fetches == ["/api/contacts", "/api/contacts/profile-picture"]
        mock.switch = True
        rejected(lambda: read_card(call, **thumb), "身份")
        mock.phone, mock.switch = SELF, False
        mock.avatar = "https://invalid.invalid/never"
        for fields in (dict(card, photo=True), thumb):
            hidden = read_card(call, **fields)
            assert not hidden["photo"] and "外部" in hidden["note"]
        mock.avatar = "data:image/svg+xml;base64,PHN2Zy8+"
        rejected(lambda: read_card(call, **thumb), "格式")
        mock.card["id"] = jid(OTHER)
        rejected(lambda: read_card(call, **card, photo=True), "格式")
        job = call("device.contact", **card, confirm=True)
        call("device.contactCancel", **job)
        call("device.contactPoll", **job, expect_error="结束")
        call("device.stop", ticket=replay["ticket"])
        rejected(lambda: read_card(call, **card), "在线")

        # Fetch the listed LID key on either route. A different LID cannot supply the bytes,
        # even if the phone number, bare key, caption and timestamp all agree.
        lid, phone = "784334656789@lid", jid(CONTACT)

        def document(key, alias=lid):
            row = message(CONTACT, key, key)
            row.update(id=f"false_{alias}_{key}", type="document", hasMedia=True,
                       _data=dict(key=dict(id=key, remoteJid=phone, remoteJidAlt=alias)))
            return row

        for route, key in [(lid, "LID"), (phone, "PN")]:
            mock.fetches.clear()
            mock.chats = [dict(id=route, phoneNumber=phone)]
            mock.messages = {route: [document(key), document(key+"BAD")]}
            for listed, alias in zip(mock.messages[route], [lid, "555999@lid"]):
                detail = document(listed["body"], alias)
                path = f"/api/files/default/{detail['id']}.txt"
                mock.files[path] = b"verified"
                detail["media"] = dict(url=f"http://localhost:{mock.port}"+path, mimetype="text/plain", filename="lid.txt")
                mock.details[f"{CHATS}/{route}/messages/{listed['id']}"] = detail
            result = receive(True)
            assert (result["linked"], result["mediaIssues"]) == (1, 1), result
            assert [p for p in mock.fetches if p in mock.files] == [f"/api/files/default/false_{lid}_{key}.txt"]
    print("WAHA synthetic media, ack and contact checks passed")


if __name__ == "__main__":
    withheld_media()
    media_after_join()
    media_receipts()
    main()
