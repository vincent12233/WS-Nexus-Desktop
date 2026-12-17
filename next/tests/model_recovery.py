"""Local model retry limits and revalidation against an offline loopback double."""
from tempfile import TemporaryDirectory
from time import monotonic, sleep

from capture import group_chat, workspace
from model import poll, service


def check(home, mock):
    with workspace(home, create=True) as call, workspace(home) as peer:
        thread = group_chat(call, account="A", name="核对重试", phone="+12025550166")["threadId"]
        call("assistant.authorize", account="A", model=True)
        call("workspace.record", threadId=thread, outgoing=True, text="How long have you been investing?")
        call("workspace.record", threadId=thread, outgoing=False, text="3 saal")
        endpoint = dict(port=mock.server_port, confirm=True, retryLocal=True)

        def start(mode, prompt, **args):
            mock.posts.clear()
            request = dict(model="本机模型 / local-demo:1", threadId=thread, mode=mode, prompt=prompt, **args)
            task = call("assistant.request", **request, confirmed=True, preview=call("assistant.preview", **request))
            item = dict(id=task["id"], threadId=thread)
            job = call("model.start", **item, token=call("model.preview", **item)["token"], **endpoint)
            return item, job

        def state(task):
            return peer("assistant.requests", queue=True, requestId=task["id"])["rows"][0]

        def backoff(job):
            end = monotonic() + 10
            while monotonic() < end:
                data = call("model.poll", ticket=job["ticket"])
                assert data["phase"] == "waiting"
                if data.get("seconds"):
                    assert data["retry"] == 1 and data["seconds"] == 2
                    return
                sleep(0.03)
            raise AssertionError("No retry countdown")

        mock.answer = [503, "[1]"]
        item, job = start("资料提取", "本次补档")
        backoff(job)
        assert len(mock.posts) == 1 and state(item)["status"] == "待接入"
        peer("model.start", **item, **endpoint, expect_error="另一个窗口")
        assert not poll(call, job)["error"]
        assert len(mock.posts) == 2 and mock.posts[0] == mock.posts[1]
        assert state(item)["status"] == "待核对" and state(item)["fields"][0]["value"] == "3 年"
        assert call("assistant.facts", threadId=thread)["rows"] == []

        mock.answer = 429
        started = monotonic()
        failed, job = start("会话摘要", "到达上限")
        result = poll(call, job)
        assert monotonic() - started >= 8 and len(mock.posts) == 3
        assert "已重试 2 次" in result["error"] and "HTTP 429" in result["error"]
        assert state(failed)["status"] == "处理失败" and state(failed)["answer"] == result["error"]

        for code, after in [(401, None), (429, "300")]:
            mock.answer, mock.retry_after = code, after
            item, job = start("会话摘要", f"拒绝重发 {code}")
            assert str(code) in poll(call, job)["error"] and len(mock.posts) == 1
        mock.retry_after = None
        mock.answer = 502
        item, job = start("回复建议", "停止等待")
        backoff(job)
        call("model.stop", ticket=job["ticket"])
        call("model.poll", ticket=job["ticket"], expect_error="已结束")
        assert state(item)["status"] == "待接入"

        call("workspace.draft", threadId=thread, text="第一版")
        item, job = start("翻译", "翻译为英文\n第一版", useDraft=True)
        backoff(job)
        assert peer("workspace.draft", threadId=thread, text="第二版", expectedDraft="第一版")["threadId"] == thread
        sleep(2.1)
        call("model.poll", ticket=job["ticket"], expect_error="草稿")
        assert len(mock.posts) == 1 and state(item)["status"] == "待接入"
        assert call("workspace.thread", threadId=thread)["draft"] == "第二版"

        item, job = start("会话摘要", "撤销授权")
        backoff(job)
        peer("assistant.authorize", account="A", model=False)
        call("model.poll", ticket=job["ticket"], expect_error="授权")
        assert len(mock.posts) == 1 and state(item)["status"] == "已撤销"


if __name__ == "__main__":
    with TemporaryDirectory() as home, service() as mock:
        check(home, mock)
    print("Local recovery: revalidation, review-only suggestions, backoff, limit, cancellation and revocation passed")
