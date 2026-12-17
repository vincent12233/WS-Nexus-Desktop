"""Exercise WAHA management through the Bridge with a loopback-only session double."""
import json
from tempfile import TemporaryDirectory

from capture import workspace
from device import Handler, OTHER, SELF, SESSION, account, grant, poll, probe, rejected, server


class SessionHandler(Handler):
    def do_GET(self):
        if self.path != SESSION or self.server.status != "MISSING":
            return super().do_GET()
        self.server.requests.append(self.path)
        self.reply(404)

    def reply(self, code):
        self.send_response(code)
        self.send_header("Content-Length", "0")
        self.end_headers()

    def do_POST(self):
        mock = self.server
        mock.requests.append(self.path)
        mock.posts.append(self.path)
        try:
            assert self.headers["Host"] == f"127.0.0.1:{mock.port}"
            assert self.headers["X-Api-Key"] == "test"
            body = self.rfile.read(int(self.headers.get("Content-Length", 0)))
            if self.path == "/api/sessions":
                assert self.headers.get_content_type() == "application/json"
                assert json.loads(body) == {"name": "default", "start": True}
                assert mock.status == "MISSING"
                mock.status = "SCAN_QR_CODE"
            else:
                assert not body
                mock.status = {
                    (SESSION + "/stop", "WORKING"): "STOPPED",
                    (SESSION + "/start", "STOPPED"): "WORKING",
                    (SESSION + "/restart", "WORKING"): "STARTING",
                    (SESSION + "/logout", "WORKING"): "MISSING",
                }[self.path, mock.status]
        except (AssertionError, KeyError, ValueError) as exc:
            mock.errors.append((self.path, str(exc)))
            self.reply(400)
            return
        self.reply(mock.post_status)


def inspect(call, mock, auth):
    result = call("device.probe", **auth, source="default", port=mock.port,
                  secret="test", consent=True, manage=True)
    assert result["phase"] == "checking"
    ticket = result["ticket"]
    state = poll(call, ticket)
    assert state["status"] == mock.status, state
    assert state["phase"] == ("ready" if mock.status == "WORKING" else "offline")
    return ticket


def control(call, ticket, operation, confirm=True):
    state = call("device.control", ticket=ticket, operation=operation, confirm=confirm)
    assert state["phase"] == "checking", state
    return poll(call, ticket)


def check(home, mock):
    mock.RequestHandlerClass = SessionHandler
    mock.status, mock.posts, mock.post_status = "MISSING", [], 204
    mock.chats = []
    with workspace(home, create=True) as call:
        a, b = account(call), account(call, "B")

        def denied(ticket, operation, reason, confirm=True):
            before = list(mock.posts)
            rejected(lambda: control(call, ticket, operation, confirm), reason)
            assert mock.posts == before

        def change(operation, status):
            denied(inspect(call, mock, a), operation, "确认", confirm=False)
            ticket = inspect(call, mock, a)
            before = len(mock.requests)
            state = control(call, ticket, operation)
            path = "/api/sessions" if operation == "create" else SESSION + "/" + operation
            assert mock.requests[before:] == [SESSION, path, SESSION], mock.requests[before:]
            assert state["status"] == status and state["phone"] == (SELF if status == "WORKING" else ""), state
            return ticket

        # An ordinary probe is read-only. Creating and starting a session does not bind an identity.
        rejected(lambda: probe(call, mock, a), "找不到")
        denied(inspect(call, mock, a), "start", "状态")
        ticket = change("create", "SCAN_QR_CODE")
        mock.status = "WORKING"
        call("device.check", ticket=ticket)
        assert poll(call, ticket)["phone"] == SELF
        for action in ("stop", "restart", "logout"):
            denied(inspect(call, mock, a), action, "本人账号")
        assert not call("device.info", **a)["phone"] and not mock.pages

        ticket = inspect(call, mock, a)
        call("device.start", ticket=ticket, scope="all", confirm=True)
        assert poll(call, ticket)["phase"] == "done"
        assert call("device.info", **a)["phone"] == SELF
        rejected(lambda: inspect(call, mock, b), "其他助理")
        denied(probe(call, mock, a)[0], "stop", "确认")
        denied(inspect(call, mock, a), "delete", "状态")

        # The identity can change after the dialog was opened but before the user confirms.
        ticket = inspect(call, mock, a)
        mock.phone = OTHER
        denied(ticket, "logout", "身份")
        rejected(lambda: inspect(call, mock, a), "身份")
        mock.phone = SELF
        ticket = inspect(call, mock, a)
        with workspace(home) as peer:
            peer("assistant.authorize", account="A", archive=False)
            denied(ticket, "stop", "授权")
            peer("assistant.authorize", account="A", archive=True)
        a = grant(call)

        change("stop", "STOPPED")
        change("start", "WORKING")
        ticket = change("restart", "STARTING")
        mock.status = "WORKING"
        call("device.check", ticket=ticket)
        assert poll(call, ticket)["phase"] == "ready"
        change("logout", "MISSING")
        assert mock.posts == ["/api/sessions"] + [SESSION + "/" + op for op in ("stop", "start", "restart", "logout")]
        assert call("device.info", **a)["phone"] == SELF and not call("device.info", **b)["phone"]

        # The service acted but returned a server error. Never repeat the mutation.
        mock.post_status = 503
        ticket = inspect(call, mock, a)
        rejected(lambda: control(call, ticket, "create"), "结果未知")
        call("device.poll", ticket=ticket, expect_error="已结束")
        assert mock.status == "SCAN_QR_CODE" and mock.posts[5:] == ["/api/sessions"]
        # Switching the transport is not a rebind. Same generation, same owner, old tickets expire.
        switch = dict(transport="device", confirm=True)
        mock.status = "WORKING"
        ticket = inspect(call, mock, a)
        rejected(lambda: call("device.transport", **a, **switch), "独占")
        call("device.stop", ticket=ticket)
        rejected(lambda: call("device.transport", **a, transport="device"), "授权")
        call("device.transport", **a, **switch)
        rejected(lambda: call("device.info", **a), "授权")
        direct = grant(call)
        assert direct["generation"] == a["generation"]
        assert call("device.info", **direct)["phone"] == SELF
        call("device.transport", **direct, transport="waha", confirm=True)
        a = grant(call)
        assert call("device.info", **a)["phone"] == SELF
        mock.phone = OTHER
        rejected(lambda: inspect(call, mock, a), "身份")
        assert call("maintenance.health")["integrity"]


if __name__ == "__main__":
    with TemporaryDirectory() as home, server() as mock:
        check(home, mock)
    print("WAHA loopback controls passed: confirmation, lifecycle, identity, grants and no retry")
