"""Synthetic Zhike 6.1 source with per-record ownership and verification edge cases."""
from contextlib import closing
import json
import sqlite3

from legacy_zhike_fixture import make as make_profiles


def make(path):
    make_profiles(path)
    tickets = [
        dict(id="T-01", customerId="Z-01", status="已确认", customer="知客样本甲", phone="9876543210",
             buyDate="2025-01-03", sellDate="2025-01-09", product="模拟一号", assistant="模拟助理",
             channel="广告", group="G-07", note="双向明细", privateField="业务无关字段"),
        dict(id="T-02", customerId="Z-02", status="已确认", date="2025-11-17", direction="买入", product="模拟二号"),
        dict(id="T-03", customerId="Z-01", status="客户自述", date="2025-01-06", direction="卖出", product="自述"),
        dict(id="T-04", customerId="unknown", status="已确认", product="无主档", buyDate="2025-02-03", phone="9876543210"),
        dict(id="T-05", customerId="Z-01", status="已确认", product="号码冲突", buyDate="2025-02-03", phone="2025550172"),
    ]
    registrations = [
        dict(id="R-01", customerId="Z-02", date="2025-11-15T14:25:36.000Z", status="已报名",
             source="线下", owner="助理乙", note="人工登记", externalRef="SIGN-01", tradeRef="TRADE-02"),
        dict(id="R-02", customerId="Z-01", date="2025-11-16", status="客户自述"),
        dict(id="R-03", customerId="Z-05", date="2025-11-17", status="已报名", note="排除记录"),
    ]
    deposits = [
        dict(id="D-01", customerId="Z-01", date="2025-11-11", status="已确认", amount=123.45,
             currency="USD", externalRef="DEMO-USD-01", tradeRef="TRADE-01", note="原表入金"),
        dict(id="D-02", customerId="Z-02", date="2025-11-12", status="待确认", amount="234", currency="INR"),
        dict(id="D-03", customerId="Z-01", date="2025-11-13", status="客户自述", amount=1, currency="USD"),
        dict(id="D-04", customerId="Z-02", date="2025-11-14", status="已确认", customer="异名客户", amount=2, currency="USD"),
        dict(id="D-05", customerId="Z-01", date="2025-11-15", status="已确认", amount=3),
        dict(id="D-06", customerId="Z-01", date="2025-11-16", status="已确认", amount=1.275, currency="USD"),
    ]
    followups = [
        dict(id="F-01", customerId="Z-01", status="completed", date="2025-11-17T09:18:30.000Z",
             method="电话", result="已联系", nextDate="2025-12-11"),
        dict(id="F-02", customerId="Z-02", date="2025-11-18", note="已回访"),
        dict(id="F-03", customerId="Z-01", date="2025-11-19", nextDate="2025-11-21"),
        dict(id="F-04", customerId="Z-04", date="2025-11-20", result="回收站记录"),
    ]
    with closing(sqlite3.connect(path)) as db, db:
        additions = dict(tickets=tickets, registrations=registrations, deposits=deposits, followups=followups,
                         settings=dict(token="凭据不应被迁移"))
        db.execute("UPDATE app_state SET json=json_patch(json,?) WHERE id=1", (json.dumps(additions, ensure_ascii=False),))
