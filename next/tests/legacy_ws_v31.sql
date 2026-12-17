-- Empty WS V31 schema, limited to the tables read by the migration tests.
-- Table, index and trigger definitions come from CrmStore.ExpectedSchema(31).
PRAGMA user_version=31;
BEGIN;
CREATE TABLE customer(id INTEGER PRIMARY KEY,name TEXT NOT NULL,raw TEXT NOT NULL,phone TEXT NOT NULL UNIQUE,
    profession TEXT,city TEXT,age INTEGER CHECK(age BETWEEN 0 AND 120),investor INTEGER,years INTEGER CHECK(years>=0),
    notes TEXT NOT NULL DEFAULT '',active INTEGER NOT NULL DEFAULT 0,vip INTEGER NOT NULL DEFAULT 0);
CREATE TABLE entry(ref TEXT PRIMARY KEY,customer_id INTEGER NOT NULL REFERENCES customer,kind INTEGER NOT NULL CHECK(kind BETWEEN 3 AND 6),
    day TEXT NOT NULL,status TEXT NOT NULL,detail TEXT NOT NULL DEFAULT '',amount_minor INTEGER,currency TEXT);
CREATE TABLE member(account TEXT NOT NULL,group_id TEXT NOT NULL,customer_id INTEGER NOT NULL REFERENCES customer,present INTEGER NOT NULL,
    at TEXT NOT NULL,PRIMARY KEY(account,group_id,customer_id));
CREATE TABLE message(id INTEGER PRIMARY KEY,account TEXT NOT NULL,source_id TEXT NOT NULL,phone TEXT NOT NULL,body TEXT NOT NULL,at TEXT NOT NULL,
    direction TEXT NOT NULL, status TEXT NOT NULL DEFAULT '', provider_key TEXT NOT NULL DEFAULT '', reply_to TEXT NOT NULL DEFAULT '', deleted_at TEXT NOT NULL DEFAULT '', deleted_scope TEXT NOT NULL DEFAULT '', edited_at TEXT NOT NULL DEFAULT '', starred INTEGER NOT NULL DEFAULT 0, forwarded INTEGER NOT NULL DEFAULT 0,UNIQUE(account,phone,source_id));
CREATE TABLE preference(name TEXT PRIMARY KEY,value TEXT NOT NULL);
CREATE TABLE account(name TEXT NOT NULL PRIMARY KEY,kind TEXT NOT NULL,folder TEXT NOT NULL DEFAULT '');
CREATE TABLE feed_state(account TEXT PRIMARY KEY REFERENCES account(name),state TEXT NOT NULL,result TEXT NOT NULL DEFAULT '');
CREATE TABLE excluded(phone TEXT PRIMARY KEY,at TEXT NOT NULL);
CREATE TABLE identity_map(account TEXT NOT NULL,identity TEXT NOT NULL,phone TEXT NOT NULL,PRIMARY KEY(account,identity));
CREATE TABLE identity_conflict(account TEXT NOT NULL,identity TEXT NOT NULL,reported TEXT NOT NULL,PRIMARY KEY(account,identity,reported));
CREATE TABLE group_title(account TEXT NOT NULL,group_id TEXT NOT NULL,title TEXT NOT NULL,PRIMARY KEY(account,group_id));
CREATE TABLE customer_ops(customer_id INTEGER PRIMARY KEY REFERENCES customer,origin TEXT NOT NULL DEFAULT '历史主档',
    owner TEXT NOT NULL DEFAULT '',stage TEXT NOT NULL DEFAULT '',qualification TEXT NOT NULL DEFAULT '', channel TEXT NOT NULL DEFAULT '', source_page TEXT NOT NULL DEFAULT '', assistant TEXT NOT NULL DEFAULT '');
CREATE TABLE cleared_message(message_id INTEGER PRIMARY KEY REFERENCES message,cleared_at TEXT NOT NULL);
CREATE TABLE archived(customer_id INTEGER PRIMARY KEY REFERENCES customer,at TEXT NOT NULL,reason TEXT NOT NULL);
CREATE TABLE deposit_review(ref TEXT PRIMARY KEY REFERENCES entry(ref),confirmed_minor INTEGER CHECK(confirmed_minor>0),
    version INTEGER NOT NULL DEFAULT 1);
CREATE TABLE workspace_origin(singleton INTEGER PRIMARY KEY CHECK(singleton=1), id TEXT NOT NULL, kind TEXT NOT NULL CHECK(kind IN ('普通','演示')));
CREATE TABLE disabled_account(name TEXT PRIMARY KEY REFERENCES account(name));
CREATE TABLE group_lifecycle(account TEXT NOT NULL,group_id TEXT NOT NULL,enabled INTEGER NOT NULL,at TEXT NOT NULL,PRIMARY KEY(account,group_id));
CREATE TABLE ledger_sheet(ref TEXT PRIMARY KEY REFERENCES entry(ref),version INTEGER NOT NULL,fields TEXT NOT NULL CHECK(json_valid(fields)));
CREATE TABLE ledger_proof(ref TEXT PRIMARY KEY REFERENCES entry(ref),name TEXT NOT NULL,body BLOB NOT NULL);
CREATE TABLE group_exclusion(account TEXT NOT NULL REFERENCES account(name), phone TEXT NOT NULL,
    PRIMARY KEY(account,phone)) WITHOUT ROWID;
CREATE TABLE device_roster(account TEXT NOT NULL REFERENCES account(name),group_id TEXT NOT NULL,
    identity TEXT NOT NULL,phone TEXT NOT NULL,present INTEGER NOT NULL,at TEXT NOT NULL,priority INTEGER NOT NULL,
    PRIMARY KEY(account,group_id,identity)) WITHOUT ROWID;
CREATE TABLE private_media(message_id INTEGER PRIMARY KEY REFERENCES message(id) ON DELETE CASCADE,
  kind TEXT NOT NULL CHECK(kind IN ('image','document','audio')),name TEXT NOT NULL,mime TEXT NOT NULL,
  payload BLOB NOT NULL CHECK(length(payload) BETWEEN 1 AND 8388608));
CREATE TABLE phone_registry(phone TEXT PRIMARY KEY,device TEXT NOT NULL,code TEXT NOT NULL,role TEXT NOT NULL,channel TEXT NOT NULL,updated TEXT NOT NULL) WITHOUT ROWID;
CREATE TABLE "inbox_group_account"(account TEXT PRIMARY KEY REFERENCES account(name),role TEXT NOT NULL CHECK(role IN('support','vip')));
CREATE TABLE monitor_joined(account TEXT NOT NULL REFERENCES account(name),group_id TEXT NOT NULL,PRIMARY KEY(account,group_id)) WITHOUT ROWID;
CREATE TABLE customer_created(customer_id INTEGER PRIMARY KEY REFERENCES customer,at TEXT NOT NULL);
CREATE TABLE reaction(message_id INTEGER NOT NULL REFERENCES message,author TEXT NOT NULL,emoji TEXT NOT NULL,at TEXT NOT NULL,
    PRIMARY KEY(message_id,author)) WITHOUT ROWID;
CREATE INDEX entry_kind ON entry(kind,customer_id);
CREATE INDEX msg_phone ON message(phone,at);
CREATE INDEX message_retention ON message(account,at,id);
CREATE TRIGGER initialize_customer_ops AFTER INSERT ON customer BEGIN INSERT INTO customer_ops(customer_id) VALUES(NEW.id); END;
CREATE INDEX member_by_customer ON member(customer_id,account,group_id);
CREATE INDEX customer_name ON customer(name);
CREATE INDEX customer_flags ON customer(vip,active,id);
CREATE INDEX ledger_page ON entry(kind,day DESC,ref);
CREATE TRIGGER guard_message_INSERT BEFORE INSERT ON message
WHEN NOT EXISTS(SELECT 1 FROM account a WHERE a.name=NEW.account AND a.kind='普通 WS' AND NOT EXISTS(SELECT 1 FROM disabled_account d WHERE d.name=a.name))
BEGIN SELECT RAISE(ABORT,'账号类型不匹配或账号已停用'); END;
CREATE TRIGGER guard_message_UPDATE BEFORE UPDATE ON message
WHEN NOT EXISTS(SELECT 1 FROM account a WHERE a.name=NEW.account AND a.kind='普通 WS' AND NOT EXISTS(SELECT 1 FROM disabled_account d WHERE d.name=a.name))
BEGIN SELECT RAISE(ABORT,'账号类型不匹配或账号已停用'); END;
CREATE TRIGGER guard_member_INSERT BEFORE INSERT ON member
WHEN NOT EXISTS(SELECT 1 FROM account a WHERE a.name=NEW.account AND a.kind='专用 WS' AND NOT EXISTS(SELECT 1 FROM disabled_account d WHERE d.name=a.name))
BEGIN SELECT RAISE(ABORT,'账号类型不匹配或账号已停用'); END;
CREATE TRIGGER guard_member_UPDATE BEFORE UPDATE ON member
WHEN NOT EXISTS(SELECT 1 FROM account a WHERE a.name=NEW.account AND a.kind='专用 WS' AND NOT EXISTS(SELECT 1 FROM disabled_account d WHERE d.name=a.name))
BEGIN SELECT RAISE(ABORT,'账号类型不匹配或账号已停用'); END;
CREATE TRIGGER guard_group_title_INSERT BEFORE INSERT ON group_title
WHEN NOT EXISTS(SELECT 1 FROM account a WHERE a.name=NEW.account AND a.kind='专用 WS' AND NOT EXISTS(SELECT 1 FROM disabled_account d WHERE d.name=a.name))
BEGIN SELECT RAISE(ABORT,'账号类型不匹配或账号已停用'); END;
CREATE TRIGGER guard_group_title_UPDATE BEFORE UPDATE ON group_title
WHEN NOT EXISTS(SELECT 1 FROM account a WHERE a.name=NEW.account AND a.kind='专用 WS' AND NOT EXISTS(SELECT 1 FROM disabled_account d WHERE d.name=a.name))
BEGIN SELECT RAISE(ABORT,'账号类型不匹配或账号已停用'); END;
CREATE TRIGGER guard_identity_map_INSERT BEFORE INSERT ON identity_map
WHEN NOT EXISTS(SELECT 1 FROM account a WHERE a.name=NEW.account AND a.kind='专用 WS' AND NOT EXISTS(SELECT 1 FROM disabled_account d WHERE d.name=a.name))
BEGIN SELECT RAISE(ABORT,'账号类型不匹配或账号已停用'); END;
CREATE TRIGGER guard_identity_map_UPDATE BEFORE UPDATE ON identity_map
WHEN NOT EXISTS(SELECT 1 FROM account a WHERE a.name=NEW.account AND a.kind='专用 WS' AND NOT EXISTS(SELECT 1 FROM disabled_account d WHERE d.name=a.name))
BEGIN SELECT RAISE(ABORT,'账号类型不匹配或账号已停用'); END;
CREATE TRIGGER guard_identity_conflict_INSERT BEFORE INSERT ON identity_conflict
WHEN NOT EXISTS(SELECT 1 FROM account a WHERE a.name=NEW.account AND a.kind='专用 WS' AND NOT EXISTS(SELECT 1 FROM disabled_account d WHERE d.name=a.name))
BEGIN SELECT RAISE(ABORT,'账号类型不匹配或账号已停用'); END;
CREATE TRIGGER guard_identity_conflict_UPDATE BEFORE UPDATE ON identity_conflict
WHEN NOT EXISTS(SELECT 1 FROM account a WHERE a.name=NEW.account AND a.kind='专用 WS' AND NOT EXISTS(SELECT 1 FROM disabled_account d WHERE d.name=a.name))
BEGIN SELECT RAISE(ABORT,'账号类型不匹配或账号已停用'); END;
CREATE TRIGGER retain_account BEFORE DELETE ON account BEGIN SELECT RAISE(ABORT,'有来源身份的账号请停用'); END;
CREATE TRIGGER stable_role BEFORE UPDATE OF name,kind ON account WHEN OLD.name<>NEW.name OR OLD.kind<>NEW.kind
BEGIN SELECT RAISE(ABORT,'账号身份与角色不可变更'); END;
CREATE INDEX members_page ON member(account,group_id,present,customer_id);
CREATE INDEX entry_owner_kind ON entry(customer_id,kind);
CREATE TRIGGER ledger_single BEFORE INSERT ON entry WHEN NEW.kind IN (4,5) AND EXISTS
    (SELECT 1 FROM entry WHERE customer_id=NEW.customer_id AND kind=NEW.kind)
    BEGIN SELECT RAISE(ABORT,'该客户在此台账已有登记，请打开原记录'); END;
CREATE TRIGGER ledger_owner BEFORE UPDATE OF kind,customer_id,ref ON entry WHEN OLD.kind<>NEW.kind OR OLD.customer_id<>NEW.customer_id OR OLD.ref<>NEW.ref
    BEGIN SELECT RAISE(ABORT,'登记归属不可更改'); END;
CREATE INDEX msg_conversation_time ON message(account,phone,at,id);
CREATE INDEX device_roster_phone ON device_roster(account,group_id,phone);
CREATE INDEX member_customer_groups ON member(account,customer_id,group_id) WHERE present=1;
CREATE INDEX device_roster_active_phone ON device_roster(account,phone,group_id) WHERE present=1 AND phone<>'';
CREATE TRIGGER clear_private_media AFTER UPDATE OF body ON message WHEN NEW.body='' BEGIN
  DELETE FROM private_media WHERE message_id=NEW.id;
END;
CREATE INDEX inbox_roster_contact ON device_roster(phone,account,group_id) WHERE present=1 AND phone<>'';
CREATE TRIGGER mark_customer_created AFTER INSERT ON customer BEGIN
    INSERT OR IGNORE INTO customer_created(customer_id,at) VALUES(NEW.id,strftime('%Y-%m-%d %H:%M:%S','now','localtime'));
END;
CREATE INDEX message_provider ON message(account,provider_key);
COMMIT;
