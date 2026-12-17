"""Explicit per-message read receipts. No real account and no chat-wide fallback."""
from tempfile import TemporaryDirectory
from time import time
from urllib.parse import unquote

from capture import group_chat, workspace
from device import CHATS, CONTACT, OTHER, SESSION, account, jid, message, rejected, server
from send_live import online, wait_for_result
from waha_outbound import Changes


class Seen(Changes):
    def do_GET(self):
        mock = self.server
        if self.path == SESSION:
            state = dict(name="default", status="WORKING", me=dict(id=jid(mock.phone)))
            if mock.engine:
                state["engine"] = dict(engine=mock.engine)
            return self.reply(200, state)
        if unquote(self.path).split("?")[0] == mock.target and mock.switch:
            mock.engine = "WEBJS"
        return super().do_GET()


def check():
    with TemporaryDirectory() as home, server() as mock, workspace(home, create=True) as call:
        rows = {k: dict(message(CONTACT, k, k, k == "OUT", int(time())-5), ack=2) for k in ("NEW", "KEY_1", "OUT")}
        mock.messages = {jid(CONTACT): list(rows.values())}
        mock.RequestHandlerClass, mock.engine, mock.target = Seen, "NOWEB", ""
        mock.writes = []
        account(call)
        call("assistant.authorize", account="A", archive=True, media=True)
        who = group_chat(call, "回环客户", CONTACT)
        ticket = online(call, mock)
        identity = dict(account="A", threadId=who["threadId"], customerId=who["id"])
        read = lambda: call("workspace.thread", **identity)
        page = read()
        saved = {row["text"]: row["id"] for row in page["messages"]}
        approval = call("device.poll", ticket=ticket)["approval"]
        proof = dict(identity, phone=CONTACT, version=who["version"], generation=page["generation"],
                     connection=ticket, approval=approval, messageId=saved["KEY_1"], expectedText="KEY_1", change="read", text="")
        outgoing = dict(proof, messageId=saved["OUT"], expectedText="OUT")
        assert not call("send.changeStatus", **outgoing)["read"] and call("send.changeStatus", **proof)["read"]
        for bad in (outgoing, dict(proof, approval=approval+1), dict(proof, connection="old"), dict(proof, text="x")):
            rejected(lambda: call("send.changePrepare", **bad), "授权|核对|连接|失效|变化")
        assert not mock.writes

        original = rows["KEY_1"]
        mid = original["id"]
        mock.target = f"{CHATS}/{jid(CONTACT)}/messages/{mid}"
        body = dict(session="default", chatId=jid(CONTACT), messageId=mid, type="read")

        def attempt(phase, engine="NOWEB", code=201, before=None, switch=False):
            mock.engine, mock.switch = engine, switch
            mock.row, mock.reads, mock.writes, mock.code, mock.after = before or original, 0, [], code, None
            op = call("send.changePrepare", **proof)["operation"]
            assert not mock.writes
            started = call("send.changeStart", **proof, operation=op, confirm=True)
            wait_for_result(call, started, phase)
            supported = engine in ("GOWS", "NOWEB")
            assert mock.reads == int(supported)
            writes = [("POST", "/api/sendSeen", body)] if supported and not before and not switch else []
            assert mock.writes == writes, mock.writes
            assert read()["messages"] == page["messages"]

        for engine in ("WEBJS", "WPP", None):
            attempt("failed", engine)
        attempt("failed", switch=True)
        attempt("failed", before=rows["NEW"])
        attempt("failed", before=dict(original, **{"from": jid(OTHER)}))
        attempt("failed", before=dict(original, body="新内容"))
        attempt("failed", before=dict(original, _data=dict(type="revoked")))
        attempt("sent")
        attempt("sent", "GOWS", 204)
        attempt("failed", code=403)
        for code in (202, 500, 0):
            attempt("unknown", code=code)
        call("device.stop", ticket=ticket)


if __name__ == "__main__":
    check()
    print("PASS WAHA single incoming read, bound identity, engine restrictions, one write, no chat-wide fallback")
