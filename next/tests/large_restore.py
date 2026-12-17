"""Run first-launch recovery with a snapshot larger than the JSON transfer limit."""
from base64 import b64encode
from contextlib import closing
from pathlib import Path
from tempfile import TemporaryDirectory
from shutil import which

from playwright.sync_api import sync_playwright
from first_restore import recover, NEW, OLD
from rotation import Window
from capture import group_chat


def attachment(i):
    return b64encode(bytes([65+i])*(7*1024*1024)).decode()


with TemporaryDirectory() as old, TemporaryDirectory() as new:
    with closing(Window(old, create=True)) as source:
        customer=group_chat(source.call, name="快照演练",phone="0968884411",account="A")
        thread=customer["threadId"]
        ids=[source.call("assistant.file",threadId=thread,filename=f"{i}.txt",data=attachment(i))["id"]
             for i in range(5)]
        plan=source.call("registry.preview",rows=[dict(phone="0968884411",device="单独设备",slot="007")])
        source.call("registry.import",**plan)
        source.call("maintenance.backup")
    file=next(Path(old).rglob("*.wsbackup"))
    assert file.stat().st_size > 32*1024*1024
    with sync_playwright() as pw:
        browser=pw.chromium.launch(executable_path=which("chromium"))
        recover(browser.new_context(offline=True),new,file,OLD)
        browser.close()
    with closing(Window(new,create=False,password=NEW)) as target:
        for i,key in enumerate(ids):
            saved=target.call("assistant.file",threadId=thread,id=key)
            assert saved["filename"]==f"{i}.txt" and saved["data"]==attachment(i)
        assert target.call("registry.list")["total"]==1
        assert target.call("workspace.snapshot")["customerCount"]==1
    print(f"Recovered {file.stat().st_size} bytes; all five attachments verified again after restart.")
