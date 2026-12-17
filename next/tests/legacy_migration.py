"""Combined WS V5 and Zhike 6.1 exports. Isolated desktop bridge, no live data."""
import shutil
import tempfile
from playwright.sync_api import expect, sync_playwright
from capture import workspace
from desktop import connect, shots
from legacy import PERSON, WS, ZH, workbook, ws


def csv_file(name, data):
    return dict(name=name + ".csv", buffer=data.encode("utf-8-sig"), mimeType="text/csv")


def linked_batch():
    # Cross the threshold at which the business importer switches to indexed matching.
    rows = []
    for n in range(251):
        customer = dict(name=f"演示{n}", phone=f"099{n:07}", legacy=True)
        rows += [dict(customer, kind="入金", day="2025-06-02", currency="USD", amount="1.20", openingReference=f"A{n}"),
                 dict(customer, kind="开户", day="2025-06-01", title="演示平台", reference=f"A{n}"),
                 dict(customer, kind="客户")]
    with tempfile.TemporaryDirectory() as home, workspace(home,create=True) as call:
        corrupt = [dict(rows[0], openingReference="A1"), *rows[1:]]
        preview = call("mixed.preview",rows=corrupt)
        assert preview["rows"][0]["status"] == "异常" and "该客户" in preview["rows"][0]["reason"]
        call("mixed.apply",rows=rows,revision=preview["revision"],expect_error="重新预览")
        assert call("workspace.snapshot")["customerCount"]==call("business.entries")["total"]==0
        preview = call("mixed.preview",rows=rows)
        imported = call("mixed.apply",rows=rows,revision=preview["revision"])
        assert imported["count"] == len(rows) and imported["issues"] == 0
        first = call("business.entries",kind="开户")["rows"][0]
        call("business.save",kind="入金",customer=first["customer"],related=first["id"],
             amount="2.00",currency="USD",day="2025-06-03")
        call("mixed.undo",batch=imported["batch"],expect_error="后续业务")
        assert call("business.entries")["total"] == 503
        print("Indexed migration, wrong-owner reference, stale preview and external link guards passed")


def check(ctx, home):
    page, proc, errors = connect(ctx, home)
    page.set_default_timeout(25000)
    expect.set_options(timeout=20000)
    dialog = page.locator("dialog[open]").last

    def click(name, scope=dialog):
        scope.get_by_role("button", name=name, exact=True).click()

    def call(action, **args):
        response = page.evaluate("([action,args])=>dispatch({id:99001,session:window.testSession,action,args})", [action,args])
        assert "error" not in response, response
        return response["result"]

    def upload(*files):
        dialog.locator("input[type=file]").set_input_files(list(files))

    try:
        page.evaluate("""() => {
          const send=window.chrome.webview.postMessage
          window.chrome.webview.postMessage=req=>{
            if(req.session)window.testSession=req.session
            send(req)
          }
        }""")
        for name in ("password", "confirm"):
            page.locator(f".entry input[name={name}]").fill("local-migration-synthetic")
        click("创建并进入",page)
        expect(page.locator(".demo-label")).to_have_text("本机加密")
        page.wait_for_function("() => !!window.testSession")
        phone = "+12025550101"
        call("registry.import", **call("registry.preview",rows=[dict(device="独立台账",phone=phone,slot="001")]))
        before = call("registry.list")
        page.keyboard.press("Control+i")
        with page.expect_download() as template:
            click("下载模板")
        click("旧项目迁移")
        upload(csv_file("手机", "设备编号,号码,手机位置\n001,0999000000,A"))
        expect(dialog).to_contain_text("独立号码清单")
        deposit = ws("币种,申报金额,已核实金额,凭证文件名,关联开户,外部流水号,核实说明,差异原因,撤销原因",
                     "入金,D-1,2025-12-05,原入金,已核实,USD,121.23,120.00,模拟.png,O-1,X-1,旧核实,手续费,")
        opening = ws("资料状态,待补项目,办理结果说明,取消原因","开户,O-1,2025-12-04,模拟平台,已开户,齐全,,模拟,")
        visits = ("客户,号码,跟进时间,方式,结果与备注,下次跟进日期\n"
                  '模拟乙,0000000001,2025-11-16T09:18,电话,"已联系,\n约好回访",2025-12-11')
        registrations = ("报名时间,客户,号码,来源,负责人,状态,备注\n"
                         "2025-11-07,模拟乙,0000000001,本地,B,已报名,演示\n"
                         "2025-11-06,模拟乙,0000000001,本地,B,客户自述,演示")
        files = [csv_file("入金",deposit), workbook(template.value.path(),opening),
                 csv_file("回访",visits), csv_file("客户",ZH), csv_file("报名",registrations)]
        upload(*files, csv_file("冲突",WS+"\n"+PERSON.replace("模拟甲","模拟丙")))
        expect(dialog).to_contain_text("知客回访")
        dialog.get_by_label("报名活动名称").fill("模拟活动")
        click("预览迁移")
        expect(dialog).to_contain_text("同号客户姓名不一致")
        click("移除",dialog.locator("tr").filter(has_text="冲突.csv"))
        click("预览迁移")
        expect(dialog).to_contain_text("将写入 6 条，跳过 1 条，0 条待复核")
        expect(dialog).to_contain_text("原表核实金额 USD 120.00")
        expect(dialog).to_contain_text("不能建立报名单")
        assert call("workspace.snapshot")["customerCount"] == call("business.entries")["total"] == 0
        assert call("business.visits")["total"] == 0
        if shots:
            page.screenshot(path=shots/"legacy-migration.png")
        click("确认写入 6 条")
        expect(page.locator("dialog[open]")).to_have_count(0)
        assert call("workspace.snapshot")["customerCount"] == 2
        entries = call("business.entries", export=True)["rows"]
        assert len(entries) == 3
        deposit, = [r for r in entries if r["kind"]=="入金"]
        assert deposit["openingReference"]=="O-1" and deposit["status"]=="待核实" and not deposit["confirmed_minor"]
        visit, = call("business.visits")["rows"]
        assert visit["stamp"]=="2025-11-16 09:18:00" and visit["account"]==""
        assert all(v in visit["details"] for v in ["已联系,\n约好回访","电话","2025-12-11"])
        assert call("business.tasks")["total"] == 0
        batch, = call("customers.audit",tab="批次")["rows"]
        details = call("mixed.details",batch=batch["id"])["rows"]
        assert len(details)==7 and any(r["sheet"]=="回访.csv" and r["line"]==2 for r in details)
        page.keyboard.press("Control+i")
        click("旧项目迁移")
        upload(*files)
        dialog.get_by_label("报名活动名称").fill("模拟活动")
        click("预览迁移")
        expect(dialog).to_contain_text("将写入 0 条，跳过 7 条，0 条待复核")
        click("关闭")
        page.keyboard.press("Control+i")
        click("旧项目迁移")
        upload(csv_file("改名",WS+"\n"+PERSON.replace("模拟甲","模拟丙")))
        click("预览迁移")
        expect(dialog).to_contain_text("旧表姓名与同号客户不符")
        click("关闭")
        click("资料治理",page)
        click("批次",page)
        click("撤销",page.locator(".crm:visible tbody"))
        click("确认撤销")
        expect(page.locator(".crm:visible tbody")).to_contain_text("已撤销")
        assert call("workspace.snapshot")["customerCount"]==call("business.entries")["total"]==0
        assert call("business.visits")["total"]==0 and call("registry.list")==before
        assert not errors,errors
        print("Combined WS + Zhike migration: origins, conflicts, safe amounts, linked deposits, replay and undo passed")
    except Exception:
        print(page.locator("body").inner_text()[-1200:],errors)
        raise
    finally:
        page.close()
        proc.stdin.close()
        proc.wait(timeout=10)


if __name__=="__main__":
    linked_batch()
    with tempfile.TemporaryDirectory() as temp, sync_playwright() as pw:
        browser=pw.chromium.launch(executable_path=shutil.which("chromium"))
        check(browser.new_context(offline=True,viewport={"width":1440,"height":900}),temp)
        browser.close()
