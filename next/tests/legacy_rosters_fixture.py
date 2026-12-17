"""Only synthetic monitor rosters in disposable WS V31 and Zhike V34 workspaces."""
from contextlib import closing
import sqlite3

from legacy_ws_fixture import make as ws_database
from legacy_zhike_fixture import make as zhike_database

WS_MONITOR = "专用 A"
ZHIKE_MONITOR = "zk-monitor"
GROUP = "120363123456789012@g.us"
TITLE = "合成核对群"
WS_TIME = "2025-02-03T09:20:00.000Z"
ZHIKE_TIME = "2025-02-05T09:20:00.000Z"


def make_ws(path, password, sql=""):
    return ws_database(path, password, f"""
        INSERT INTO account(name,kind) VALUES('客服群专席','专用 WS');
        INSERT INTO inbox_group_account VALUES('客服群专席','support');
        INSERT INTO group_title VALUES
            ('专用 A','{GROUP}','{TITLE}'),('专用 A','invalid','无群号'),
            ('专用 A','98765@g.us','旧群停用'),('专用 B','{GROUP}','禁用账号'),
            ('客服群专席','{GROUP}','客服专席');
        INSERT INTO group_lifecycle VALUES('专用 A','98765@g.us',0,'{WS_TIME}');
        INSERT INTO member SELECT account,group_id,1,1,'{WS_TIME}' FROM group_title;
        INSERT INTO member VALUES('专用 A','{GROUP}',3,1,'{WS_TIME}'),
            ('专用 A','{GROUP}',4,1,'{WS_TIME}'),('专用 A','{GROUP}',5,0,'{WS_TIME}');
        INSERT INTO group_exclusion VALUES('专用 A','+12025550107');
        INSERT INTO device_roster VALUES
            ('专用 A','{GROUP}','12025550101@s.whatsapp.net','+12025550101',1,'{WS_TIME}',1),
            ('专用 A','{GROUP}','12025550102@s.whatsapp.net','+12025550102',1,'{WS_TIME}',1),
            ('专用 A','{GROUP}','12025550106@s.whatsapp.net','+12025550106',1,'unknown',1),
            ('专用 A','{GROUP}','12025550107@s.whatsapp.net','+12025550107',1,'{WS_TIME}',1),
            ('专用 A','{GROUP}','12025550108@s.whatsapp.net','+12025550108',0,'{WS_TIME}',1);
        INSERT INTO disabled_account VALUES('专用 B');
    """ + sql)


def make_zhike(path, sql=""):
    zhike_database(path)
    with closing(sqlite3.connect(path)) as db, db:
        db.executescript(f"""
            CREATE TABLE ws_accounts(id TEXT PRIMARY KEY,purpose TEXT,enabled INTEGER);
            CREATE TABLE ws_group_catalog(account_id TEXT,group_jid TEXT,group_name TEXT,status TEXT,
                PRIMARY KEY(account_id,group_jid));
            CREATE TABLE ws_group_monitor_profiles(id TEXT PRIMARY KEY,account_id TEXT,enabled INTEGER);
            CREATE TABLE ws_group_monitor_targets(profile_id TEXT,account_id TEXT,group_jid TEXT,group_name TEXT,
                enabled INTEGER,PRIMARY KEY(profile_id,group_jid));
            CREATE TABLE ws_group_members(account_id TEXT,group_jid TEXT,member_jid TEXT,member_phone TEXT,
                display_name TEXT,role TEXT,status TEXT,last_seen_at TEXT,source TEXT,manual_locked INTEGER,
                PRIMARY KEY(account_id,group_jid,member_jid));
            CREATE TABLE customer_group_memberships(account_id TEXT,group_jid TEXT,member_jid TEXT,member_phone TEXT,
                customer_id TEXT,status TEXT,manual_locked INTEGER,review_reason TEXT,
                PRIMARY KEY(account_id,group_jid,member_jid));
            INSERT INTO ws_accounts VALUES('{ZHIKE_MONITOR}','group-monitor',1),('disabled','group-monitor',0),
                ('other','ordinary',1);
            INSERT INTO ws_group_catalog SELECT id,'{GROUP}','{TITLE}','active' FROM ws_accounts;
            INSERT INTO ws_group_monitor_profiles SELECT 'P-'||id,id,1 FROM ws_accounts;
            INSERT INTO ws_group_monitor_targets SELECT 'P-'||id,id,'{GROUP}','{TITLE}',1 FROM ws_accounts;
            INSERT INTO ws_group_members SELECT id,'{GROUP}','2025550172','2025550172','群友乙','admin',
                'active','{ZHIKE_TIME}','ws-native-group-monitor',0 FROM ws_accounts;
            INSERT INTO customer_group_memberships VALUES
                ('{ZHIKE_MONITOR}','{GROUP}','2025550172','2025550172','Z-02','在群',0,''),
                ('{ZHIKE_MONITOR}','{GROUP}','2025550180','2025550180','','已退群',0,'');
        """)
        for n, name, state, locked in [
            (174, "已封存", "active", 0), (175, "已排除", "active", 0),
            (176, "已退群", "left", 0), (177, "人工锁定", "active", 1),
            (178, "群友丙", "active", 0), (179, "时间待核", "active", 0), (180, "关系冲突", "active", 0),
        ]:
            phone = f"2025550{n}"
            db.execute("INSERT INTO ws_group_members VALUES(?,?,?,?,?,'member',?,?, 'ws-native-group-monitor',?)",
                       (ZHIKE_MONITOR, GROUP, phone, phone, name, state, "unknown" if n == 179 else ZHIKE_TIME, locked))
        if sql:
            db.executescript(sql)
