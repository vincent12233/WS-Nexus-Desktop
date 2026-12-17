"""Synthetic one-to-one conversations, using the original WS schema and the Zhike 6.1 projection."""
from contextlib import closing
import json
import sqlite3

from legacy_zhike_fixture import make as zhike_database
from legacy_ws_fixture import make as ws_database


WS_MEDIA = """
    INSERT INTO message(account,source_id,phone,body,at,direction) VALUES
      ('普通 A','WS-MEDIA/receipt','+12025550101','文件 · 回执.txt'||char(10)||'附件说明','2025-02-03T09:21:00Z','收件'),
      ('普通 A','WS-MEDIA/voice','+12025550101','语音 · 答复.ogg','2025-02-03T09:21:01Z','发件'),
      ('普通 A','WS-MEDIA/invalid','+12025550101','伪装图片不应迁入','2025-02-03T09:21:02Z','收件'),
      ('普通 A','WS-MEDIA/group@g.us','+12025550101','群附件不应迁入','2025-02-03T09:21:03Z','收件'),
      ('普通 A','WS-MEDIA/unknown','+12025550109','未关联附件不应迁入','2025-02-03T09:21:04Z','收件');
    UPDATE message SET source_id='WS-MEDIA/'||source_id WHERE source_id IN ('cleared','removed');
    INSERT INTO private_media SELECT id,'audio','答复.ogg','audio/ogg',CAST('OggS-test' AS BLOB)
        FROM message WHERE source_id='WS-MEDIA/voice';
    INSERT INTO private_media SELECT id,'image','错误.png','image/png',X'1234'
        FROM message WHERE source_id='WS-MEDIA/invalid';
    INSERT INTO private_media SELECT id,'document','回执.txt','text/plain',CAST('synthetic-secret' AS BLOB)
        FROM message WHERE source_id='WS-MEDIA/receipt';
    INSERT INTO private_media SELECT id,'document','不应迁入.txt','text/plain',CAST('hidden' AS BLOB)
        FROM message WHERE source_id IN ('WS-MEDIA/unknown','WS-MEDIA/group@g.us','WS-MEDIA/removed','WS-MEDIA/cleared');
"""


def make_ws(path, password, sql=""):
    return ws_database(path, password, """
        DELETE FROM message;
        INSERT INTO message(account,source_id,phone,body,at,direction,status) VALUES
          ('普通 A','WS-CHAT/in','+12025550101','旧 WS 来信','2025-02-03T09:20:00.0000000+00:00','收件','delivered'),
          ('普通 A','WS-CHAT/out','+12025550101','旧 WS 回复','2025-02-03T09:20:01.0000000+00:00','发件','sent'),
          ('普通 A','WS-CHAT/bad','+12025550101','时间不应迁入','未识别时间','收件',''),
          ('普通 A','WS-CHAT/unknown','+12025550109','旧 WS 待关联','2025-02-03T09:20:02.0000000+00:00','收件',''),
          ('普通 B','inactive','+12025550101','停用不应迁入','2025-02-03T09:20:03Z','收件',''),
          ('普通 A','removed','+12025550101','删除不应迁入','2025-02-03T09:20:03Z','发件',''),
          ('普通 A','failed','+12025550101','失败不应迁入','2025-02-03T09:20:03Z','发件','failed'),
          ('普通 A','media','+12025550101','附件不应迁入','2025-02-03T09:20:03Z','收件',''),
          ('普通 A','cleared','+12025550101','清理不应迁入','2025-02-03T09:20:03Z','收件',''),
          ('普通 A','archived','+12025550103','封存不应迁入','2025-02-03T09:20:03Z','收件',''),
          ('普通 A','excluded','+12025550104','排除不应迁入','2025-02-03T09:20:03Z','收件','');
        INSERT INTO disabled_account VALUES('普通 B');
        UPDATE message SET deleted_at='2025-02-04T00:00:00Z' WHERE source_id='removed';
        INSERT INTO private_media SELECT id,'document','私密附件','application/octet-stream',X'01'
            FROM message WHERE source_id='media';
        INSERT INTO cleared_message SELECT id,'2025-02-04T00:00:00Z' FROM message WHERE source_id='cleared';
    """ + sql)


def make_zhike(path, sql=""):
    zhike_database(path)
    with closing(sqlite3.connect(path)) as db, db:
        db.executescript("""
            CREATE TABLE ws_accounts(id TEXT PRIMARY KEY, enabled INTEGER NOT NULL, purpose TEXT NOT NULL);
            CREATE TABLE ws_conversations(id TEXT PRIMARY KEY,account_id TEXT NOT NULL,external_id TEXT NOT NULL,
                customer_id TEXT NOT NULL DEFAULT '',data_json TEXT NOT NULL DEFAULT '{}',UNIQUE(account_id,external_id));
            CREATE TABLE ws_messages(id TEXT PRIMARY KEY,account_id TEXT NOT NULL,conversation_id TEXT NOT NULL,
                external_id TEXT NOT NULL DEFAULT '',direction TEXT NOT NULL,original_text TEXT NOT NULL,
                translated_text TEXT NOT NULL DEFAULT '译文不应迁入',order_no INTEGER NOT NULL DEFAULT 0,
                data_json TEXT NOT NULL DEFAULT '{}',created_at TEXT NOT NULL);
            CREATE UNIQUE INDEX idx_ws_messages_external ON ws_messages(account_id,conversation_id,external_id) WHERE external_id<>'';
            CREATE INDEX idx_ws_messages_conversation_order ON ws_messages(account_id,conversation_id,order_no,created_at);
            INSERT INTO ws_accounts VALUES ('assist-1',1,'ordinary'),('monitor',1,'group-monitor'),('inactive',0,'ordinary');
            INSERT INTO ws_conversations(id,account_id,external_id,data_json) VALUES
              ('C1','assist-1','12025550101@c.us','{"conversationType":"direct"}'),
              ('C9','assist-1','12025550109@s.whatsapp.net','{"conversationType":"direct"}'),
              ('D','inactive','12025550101@c.us','{}'),
              ('M','monitor','12025550102@c.us','{}'),
              ('G','assist-1','12025550103@g.us','{"conversationType":"direct"}'),
              ('V','assist-1','12025550104@c.us','{"vipGroup":true}'),
              ('L','assist-1','12025550105@lid','{}'),
              ('X','assist-1','2025550175@c.us','{}'),
              ('A1','assist-1','12025550107@c.us','{}'),
              ('A2','assist-1','12025550107@s.whatsapp.net','{}'),
              ('P','assist-1','12025550108@c.us','{"retentionClearedAt":"2025-02-01"}');
            INSERT INTO ws_messages(id,account_id,conversation_id,direction,original_text,created_at)
              SELECT 'blocked'||id,account_id,id,'receive','其他会话不应迁入','2025-02-03T09:20:04Z'
              FROM ws_conversations WHERE id NOT IN ('C1','C9');
        """)
        messages = [
            ("C1", "receive", "知客来信", dict(source="ordinary-linked-history")),
            ("C1", "send", "知客回复", dict(source="ws-webview2", sentAtKnown=True, sentAt="2025-02-03T09:20:01Z")),
            ("C9", "receive", "知客待关联", dict(source="ordinary-linked-history")),
            ("C1", "receive", "时间不应迁入", dict(source="ws-webview2", sentAtKnown=False, timestampSource="unparsed")),
            ("C1", "send", "附件不应迁入", dict(hasMedia=True)),
            ("C1", "receive", "清理不应迁入", dict(retentionClearedAt="2025-02-01")),
            ("C1", "receive", "预览不应迁入", dict(source="ws-list-preview")),
            ("C1", "receive", "副本不应迁入", dict(duplicateExternalId="false_12025550101@c.us_0")),
        ]
        for n, (chat, direction, text, meta) in enumerate(messages):
            outgoing = "true" if direction == "send" else "false"
            external = "" if "duplicateExternalId" in meta else f"{outgoing}_1202555010{chat[-1]}@c.us_{n}"
            db.execute("""INSERT INTO ws_messages(id,account_id,conversation_id,external_id,direction,original_text,data_json,created_at)
                        VALUES(?,'assist-1',?,?,?,?,?,?)""", (f"m{n}", chat, external, direction, text,
                        json.dumps(meta), f"2025-02-03T09:20:{n:02d}Z"))
        if sql:
            db.executescript(sql)
