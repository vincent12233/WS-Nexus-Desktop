"""Use only a loopback HTTP double and disposable SQLCipher workspaces."""
from contextlib import contextmanager
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
import json
from tempfile import TemporaryDirectory
from threading import Event, Thread
from time import monotonic, sleep

from capture import group_chat, workspace


class Handler(BaseHTTPRequestHandler):
    def log_message(self, *args):
        pass

    def reply(self, body, status=200):
        data = body if isinstance(body, bytes) else json.dumps(body).encode()
        self.send_response(status)
        if status == 302:
            self.send_header("Location", "/redirect")
        if getattr(self.server, "retry_after", None):
            self.send_header("Retry-After", self.server.retry_after)
        self.send_header("Content-Type", "application/json")
        self.send_header("Content-Length", str(len(data)))
        self.end_headers()
        try:
            self.wfile.write(data)
        except (BrokenPipeError, ConnectionResetError):
            pass

    def do_GET(self):
        self.server.gets.append(self.path)
        self.reply({"data": [{"id": "local-demo:1"}, {"id": "sk-test"}, {"id": "local-demo:1"}]})

    def do_POST(self):
        assert self.path == "/v1/chat/completions"
        assert self.headers["Host"] == "127.0.0.1:" + str(self.server.server_port)
        assert "Authorization" not in self.headers
        body = json.loads(self.rfile.read(int(self.headers["Content-Length"])))
        self.server.posts.append(body)
        answer = self.server.answer
        if isinstance(answer, list):
            answer = answer.pop(0)
        self.server.started.set()
        assert self.server.wait.wait(15)
        if type(answer) is int:
            self.reply({"error": "DO NOT SAVE"}, answer)
        elif type(answer) is bytes:
            self.reply(answer)
        else:
            self.reply(dict(choices=[dict(message=dict(role="assistant", content=answer), finish_reason="stop")]))


@contextmanager
def service():
    with ThreadingHTTPServer(("127.0.0.1", 0), Handler) as m:
        m.gets, m.posts, m.answer = [], [], "合成答复"
        m.started, m.wait = Event(), Event()
        m.wait.set()
        thread = Thread(target=m.serve_forever, daemon=True)
        thread.start()
        try:
            yield m
        finally:
            m.wait.set()
            m.shutdown()
            thread.join()


def poll(call, run):
    end = monotonic() + 15
    while monotonic() < end:
        result = call("model.poll", ticket=run["ticket"])
        if result["phase"] == "done":
            return result
        sleep(0.02)
    raise AssertionError("No response")


def check(m, home):
    with workspace(home, create=True) as call, workspace(home) as peer:
        phone = "+12025550187"
        target = group_chat(call, account="A", name="仅测试", phone=phone)
        tid = target["threadId"]
        other = call("workspace.start", customerId=target["id"], account="B")["threadId"]
        call("workspace.record", threadId=other, outgoing=False, text="不可见的B")
        call("assistant.authorize", account="A", model=True)
        call("workspace.record", threadId=tid, outgoing=True, text="How long have you been investing?")
        call("workspace.record", threadId=tid, outgoing=False, text="3 saal")
        endpoint = dict(port=m.server_port, confirm=True)

        def create(mode, prompt, thread=tid, **args):
            request = dict(mode=mode, model="本机模型 / local-demo:1", prompt=prompt, threadId=thread, **args)
            preview = call("assistant.preview", **request)
            return dict(call("assistant.request", **request, confirmed=True, preview=preview), threadId=thread)

        def details(ticket):
            return next(r for r in call("assistant.requests", queue=True)["rows"] if r["id"] == ticket["id"])

        def run(ticket, client=call):
            raw = client("model.preview", **ticket)
            return client("model.start", **ticket, **endpoint, token=raw["token"])

        call("model.discover", port=m.server_port, expect_error="确认")
        call("model.discover", port=65536, confirm=True, expect_error="端口")
        call("assistant.preview", model="本机模型 / sk-secrethere", mode="通用问答", prompt="问", expect_error="密钥")
        assert not m.gets
        assert poll(call, call("model.discover", **endpoint))["models"] == ["local-demo:1"]
        task = create("会话摘要", "核对")
        call("assistant.replyFile", **task, op="export", expect_error="混用")
        info = call("model.preview", **task)
        call("model.start", **task, **endpoint, token="old", expect_error="重新预览")
        call("model.start", **task, port=m.server_port, token=info["token"], expect_error="确认")
        assert not m.posts
        m.wait.clear()
        waiting = run(task)
        assert m.started.wait(10)
        assert m.posts == [dict(model="local-demo:1", stream=False, messages=[
            dict(role="system", content=info["instruction"]), dict(role="user", content=info["text"])])]
        assert "不可见的B" not in info["text"] and phone not in info["text"]
        peer("model.start", **task, **endpoint, token=info["token"], expect_error="另一个窗口")
        call("model.stop", ticket=waiting["ticket"])
        m.wait.set()
        call("model.poll", ticket=waiting["ticket"], expect_error="已结束")
        call("model.start", **task, **endpoint, token=info["token"], expect_error="重新预览")
        assert details(task)["status"] == "待接入"

        for error in (302, 429, b"x" * 530000, b'{"choices":[]}'):
            m.answer = error
            assert poll(call, run(task))["error"]
            state = details(task)
            assert state["status"] == "处理失败" and "DO NOT SAVE" not in state["answer"]
            call("assistant.replyFile", **task, op="retry")
        assert m.gets == ["/v1/models"]
        m.answer = "核对本人回复"
        assert not poll(call, run(task))["error"]
        assert details(task)["status"] == "待核对"
        call("assistant.replyFile", **task, op="reject")

        m.answer = "[999]"
        extraction = create("资料提取", "提取")
        assert poll(call, run(extraction))["error"]
        call("assistant.replyFile", **extraction, op="retry")
        m.answer = "[1]"
        assert not poll(call, run(extraction))["error"]
        assert call("assistant.facts", threadId=tid)["rows"] == []
        call("assistant.replyFile", **extraction, op="approve")
        fact, = call("assistant.facts", threadId=tid)["rows"]
        assert not fact["years"] and fact["suggestion"] == "3 年" and fact["answer"] == "3 saal"
        assert "本机请求" in fact["reason"]
        call("assistant.resolve", id=fact["id"], customerId=target["id"], version=fact["version"],
             result="accept", value="3 年")

        call("workspace.draft", threadId=tid, text="原始草稿")
        draft = create("翻译", "翻译为英文\n原始草稿", useDraft=True)
        m.answer = "Synthetic draft"
        assert not poll(call, run(draft))["error"]
        call("assistant.replyFile", **draft, op="apply", expect_error="状态")
        assert call("workspace.thread", threadId=tid)["draft"] == "原始草稿"
        for op in ("approve", "apply", "restore"):
            call("assistant.replyFile", **draft, op=op)
            assert call("workspace.thread", threadId=tid)["draft"] == ("Synthetic draft" if op == "apply" else "原始草稿")

        m.started.clear()
        m.wait.clear()
        request = create("回复建议", "核对撤权")
        waiting = run(request)
        assert m.started.wait(10)
        peer("assistant.authorize", account="A", model=False)
        peer("assistant.authorize", account="A", model=True)
        call("model.poll", ticket=waiting["ticket"], expect_error="授权")
        m.wait.set()
        assert details(request)["status"] == "已撤销" and details(request)["answer"] == ""
        general = create("运营分析", "今日简报", thread=0)
        m.answer = "合成简报"
        assert not poll(call, run(general))["error"]
        assert phone not in m.posts[-1]["messages"][1]["content"]
        assert details(general)["answer"] == m.answer

    with workspace(home) as call:
        assert call("assistant.requests", queue=True)["rows"][0]["answer"] == "合成简报"


if __name__ == "__main__":
    with service() as m, TemporaryDirectory() as home:
        check(m, home)
    print("Local model HTTP scope, review, evidence, lease, stop, revoke, replay, retry and restart passed.")
