"""WAHA writes must use the original peer and key, with independent readback and no resend."""
from tempfile import TemporaryDirectory
from time import time
from urllib.parse import unquote, urlsplit
import json

from capture import group_chat, workspace
from device import CHATS, CONTACT, OTHER, Handler, account, jid, message, server
from send_live import online, wait_for_result
from waha_changes import edit, key


class Changes(Handler):
    def reply(self, status, payload=None):
        data = b"" if payload is None else json.dumps(payload).encode()
        self.send_response(status)
        self.send_header("Content-Type", "application/json")
        self.send_header("Content-Length", str(len(data)))
        self.end_headers()
        self.wfile.write(data)

    def do_GET(self):
        mock = self.server
        path = urlsplit(self.path)
        if unquote(path.path) != mock.target:
            return super().do_GET()
        assert self.headers.get("X-Api-Key") == "test" and path.query == "downloadMedia=false"
        mock.reads += 1
        self.reply(200 if mock.row else 404, mock.row)

    def write(self):
        mock = self.server
        body = self.rfile.read(int(self.headers.get("Content-Length", 0)))
        mock.writes.append((self.command, unquote(self.path), json.loads(body) if body else None))
        assert self.headers.get("X-Api-Key") == "test"
        mock.row = mock.after() if callable(mock.after) else mock.after
        if mock.code == 0:
            self.close_connection = True
            return
        # A successful write may return an empty body. The original must independently match.
        self.reply(mock.code)

    do_PUT = do_DELETE = do_POST = write


def check():
    with TemporaryDirectory() as home, server() as mock, workspace(home, create=True) as call:
        now = int(time())
        records = {k: dict(message(CONTACT, k, k, True, now-60), ack=2)
                   for k in ("EDIT","REVOKE","STALE","WRONG","OLD","DENY","NOAUTH",
                             "MISSING","UNCHANGED","BROKEN","DROPPED","UNRELATED")}
        mock.messages = {jid(CONTACT): list(records.values())}
        mock.RequestHandlerClass = Changes
        mock.target = ""
        account(call)
        call("assistant.authorize", account="A", archive=True, media=True)
        person = group_chat(call, "回环私聊", CONTACT)
        ticket = online(call, mock)
        identity = dict(account="A",threadId=person["threadId"],customerId=person["id"])
        read = lambda: call("workspace.thread", **identity)
        page = read()
        saved = {m["text"]: m for m in page["messages"]}
        assert set(saved)==set(records)

        def attempt(k, phase, text="", before=None, after=None, code=200):
            peer = jid(CONTACT)
            mock.target = f"{CHATS}/{peer}/messages/true_{peer}_{k}"
            mock.row = before or records[k]
            mock.after, mock.code, mock.writes, mock.reads = after, code, [], 0
            proof = dict(identity, phone=CONTACT, version=person["version"], generation=page["generation"],
                         messageId=saved[k]["id"], expectedText=k, change="edit" if text else "revoke", text=text)
            op = call("send.changePrepare", **proof)["operation"]
            result = call("send.changeStart", **proof, operation=op, confirm=True)
            wait_for_result(call, result, phase)
            if phase == "unknown":
                assert call("send.changeStatus", **proof)["pending"] == op
                call("send.changePrepare", **proof, expect_error="已阻止重复提交")
            write = ("PUT",mock.target,dict(text=text,linkPreview=False)) if text else ("DELETE",mock.target,None)
            assert mock.writes == ([] if before else [write]), mock.writes
            assert mock.reads == (2 if not before and 200<=code<300 else 1), mock.reads
            updated = read()["messages"]
            assert len(updated)==len(saved)
            row = next(m for m in updated if m["id"]==saved[k]["id"])
            if phase=="sent":
                assert row["text"]==(text or "[消息已撤回]") and row["change"]==proof["change"]
            else:
                assert row["text"]==k and not row["change"]

        attempt("EDIT","sent","改为周五",after=edit(records["EDIT"],"改为周五",now))
        revoked = dict(message(CONTACT,"CONTROL","",True,now),
                       _data=dict(type="revoked",protocolMessageKey=key("REVOKE",True)))
        attempt("REVOKE","sent",after=revoked,code=204)
        attempt("STALE","failed",before=dict(records["STALE"],body="手机已改"))
        attempt("WRONG","failed",before=dict(records["WRONG"],to=jid(OTHER)))
        attempt("OLD","failed",before=dict(records["OLD"],timestamp=now-3*86400))
        attempt("DENY","failed",before=dict(records["DENY"],canRevoke=False))
        attempt("NOAUTH","failed",code=403)
        attempt("MISSING","unknown",code=204)
        attempt("UNCHANGED","unknown","新稿",after=dict(records["UNCHANGED"],body="新稿"))
        attempt("BROKEN","unknown",code=500)
        attempt("DROPPED","unknown","断线后核对",code=0)
        attempt("UNRELATED","unknown",after=revoked)
        call("device.stop",ticket=ticket)


if __name__ == "__main__":
    check()
    print("PASS WAHA private edit/revoke, preflight, explicit readback, uncertain outcomes and single writes")
