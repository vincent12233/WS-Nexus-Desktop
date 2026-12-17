"""WAHA group attachments in an isolated workspace. All media and accounts are synthetic."""
from base64 import b64decode
from tempfile import TemporaryDirectory
from urllib.parse import parse_qs, unquote, urlsplit

from capture import workspace
from device import solid_png
from seat_online import FIRST, SECOND, PEER, TITLE, Handler, Server, connect, settled, watch


class Files(Handler):
    def do_GET(self):
        url = urlsplit(self.path)
        path = unquote(url.path)
        if path not in self.server.files:
            return super().do_GET()
        assert self.headers["X-Api-Key"] == "test"
        self.server.fetches.append(path)
        data = self.server.files[path]
        if isinstance(data, list):
            data = data.pop(0)
        if isinstance(data, int):
            return self.reply({}, data)
        if isinstance(data, dict):
            assert parse_qs(url.query) == {"downloadMedia": ["true"]}
            return self.reply(data)
        self.send_response(200)
        self.send_header("Content-Length", str(len(data)))
        self.end_headers()
        self.wfile.write(data)


def add(server, name="计划.txt", data=b"hello", mime="text/plain", caption="活动说明",
        group=FIRST, role="support", sender=PEER):
    row = server.incoming(role, group, caption, sender)
    path = f"/api/files/{role}/{row['id']}.{name.split('.')[-1]}"
    row.update(hasMedia=True, type="document",
               media=dict(url=f"http://localhost:{server.port}"+path, filename=name, mimetype=mime))
    server.files[path] = data
    return row


def check(call, server):
    server.RequestHandlerClass = Files
    server.files, server.fetches = {}, []
    call("maintenance.account", operation="bind", code="S", role="support", binding="测试客服", scope="all")
    call("maintenance.exclude", phone="12025550134", reason="测试排除")
    seat = connect(call, server, send=False)
    original = add(server)
    detail = f"/api/support/chats/{FIRST}/messages/{original['id']}"
    server.files[detail] = original.copy()
    original.update(media=None, body="")
    add(server, "图.png", b64decode(solid_png()), "image/png")
    add(server, "语音.ogg", b"OggS-sample", "audio/ogg", "")
    video = add(server, "讲解.mp4", b"\0\0\0\x14ftypisom", "video/mp4", "步骤")
    server.messages["support", FIRST].insert(0, video.copy())
    expected = set(server.files)
    add(server, sender="12025550134@c.us")
    add(server, sender="111@lid")
    add(server, group=SECOND)
    add(server)["viewOnce"] = True
    add(server)["_data"] = dict(message=dict(imageMessage=dict(viewOnce=True)))
    add(server)["chatId"] = SECOND
    add(server)["media"]["url"] = "https://invalid.invalid/never"
    changed = add(server, "未核对.txt")
    changed_detail = f"/api/support/chats/{FIRST}/messages/{changed['id']}"
    server.files[changed_detail] = dict(changed, id=changed["id"].rsplit("_", 1)[0], participant="12025550139@c.us")
    changed["media"] = None
    expected.add(changed_detail)
    for row in [*server.messages["support", FIRST], server.files[detail], server.files[changed_detail]]:
        row["timestamp"] = 1730000000
    server.incoming("support", FIRST, "之前保存的文字", stamp=1730000001)
    # Start with text only. A later grant must still reach older files.
    one = watch(call, seat, FIRST)
    other = watch(call, seat, SECOND)
    state = settled(call, seat)
    assert not server.fetches
    assert not any(m["filename"] for m in call("assistant.room", **one)["messages"])

    def resume():
        call("seat.unwatch", **one)
        call("seat.watch", **one, title=TITLE, confirm=True, media=True)
        return settled(call, seat, state["rounds"])

    server.page_size = 100
    state = resume()
    assert set(server.fetches) == expected and len(server.fetches) == len(expected), server.fetches
    page = call("assistant.room", **one)
    files = {m["filename"]: m for m in page["messages"] if m["filename"]}
    assert files.keys() == {"计划.txt", "图.png", "语音.ogg", "讲解.mp4"}
    text = files["计划.txt"]
    assert text["size"] == 5 and text["text"] == "[附件] 计划.txt\n活动说明" and "data" not in text
    assert files["语音.ogg"]["text"] == "[附件] 语音.ogg"
    assert b64decode(call("assistant.room", **one, op="file", messageId=text["id"])["data"]) == b"hello"
    call("assistant.room", **other, op="file", messageId=text["id"], expect_error="此群没有")
    server.fetches.clear()
    server.files[detail]["body"] = "重放的说明"
    state = resume()
    assert server.fetches == [changed_detail] and call("assistant.room", **one)["messages"] == page["messages"]

    # Some retries return just the caption under the same platform ID.
    original.update(type="chat", hasMedia=False, body="活动说明")
    state = resume()
    assert call("assistant.room", **one)["messages"] == page["messages"]

    # A saved attachment can itself be the next scan boundary.
    server.page_size = 1
    add(server, "最新.txt")
    call("device.now", **seat)
    state = settled(call, seat, state["rounds"])
    server.pages.clear()
    server.fetches.clear()
    call("device.now", **seat)
    state = settled(call, seat, state["rounds"])
    assert [p for _, group, p in server.pages if group == FIRST] == [0, 1]
    assert not server.fetches

    # A newer text becomes the next scan boundary. Recover a transient file failure
    # on this page without restarting the scan or retrying a permanent error.
    def file(name, data):
        return urlsplit(add(server, name, data)["media"]["url"]).path

    temporary = file("临时.txt", [503, b"ok"])
    unavailable = file("不可用.txt", 503)
    missing = file("不存在.txt", 404)
    server.incoming("support", FIRST, "文件之后的来信")
    call("device.now", **seat)
    settled(call, seat, state["rounds"])
    assert server.fetches == [missing, unavailable, unavailable, temporary, temporary], server.fetches
    messages = call("assistant.room", **one)["messages"]
    assert sum(m["filename"] == "临时.txt" for m in messages) == 1
    assert any(m["text"] == "文件之后的来信" for m in messages)
    assert not server.posts


if __name__ == "__main__":
    with TemporaryDirectory() as home, workspace(home, create=True) as call, Server() as server:
        check(call, server)
    print("Group media grants, file scope, captions, exclusions and replay passed")
