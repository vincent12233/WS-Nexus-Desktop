"""Synthetic SQLCipher .wsbackup files using only the WS V31 migration schema."""
import hashlib
from functools import cache
from pathlib import Path
from subprocess import run
from tempfile import TemporaryDirectory

SCHEMA = Path(__file__).with_name("legacy_ws_v31.sql").read_text(encoding="utf8")
SEED = """
BEGIN;
INSERT INTO account(name,kind) VALUES
    ('普通 A','普通 WS'),('普通 B','普通 WS'),('专用 A','专用 WS'),('专用 B','专用 WS');
INSERT INTO workspace_origin VALUES(1,'1234567890ABCDEF1234567890ABCDEF','普通');
INSERT INTO customer VALUES
    (1,'合成甲','+1 (202) 555-0101','+12025550101','教师','孟买',35,1,7,'合成备注',1,1),
    (2,'合成乙','+12025550102','+12025550102',NULL,NULL,NULL,0,NULL,'',0,0),
    (3,'封存甲','+12025550103','+12025550103',NULL,NULL,NULL,NULL,NULL,'隔离数据',0,0),
    (4,'排除乙','+12025550104','+12025550104',NULL,NULL,NULL,NULL,NULL,'隔离数据',0,0),
    (5,'号码不符','+12025550105','+12025550195',NULL,NULL,NULL,NULL,NULL,'',0,0);
UPDATE customer_ops SET channel='线下',source_page='体验课',assistant='助理甲',
    owner='林',stage='跟进中',qualification='A' WHERE customer_id=1;
DELETE FROM customer_created;
INSERT INTO customer_created VALUES(1,'2025-02-03 09:20:00');
INSERT INTO archived VALUES(3,'2025-01-01','隔离数据');
INSERT INTO excluded VALUES('+12025550104','2025-01-01');
INSERT INTO phone_registry VALUES('+12025550101','隔离数据','001','','','2025-01-01');
INSERT INTO message(account,source_id,phone,body,at,direction)
    VALUES('普通 A','test','+12025550101','隔离数据','2025-01-01','收件');
INSERT INTO entry(ref,customer_id,kind,day,status,detail) VALUES('TEST',1,4,'2025-01-01','待确认','隔离数据');
COMMIT;
"""


@cache
def _generator():
    # Match the SQLCipher provider in Nexus.Core without compiling either application.
    temp = TemporaryDirectory()
    folder = Path(temp.name)
    (folder / "Fixture.csproj").write_text("""
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <OutputType>Exe</OutputType>
    <TargetFramework>net10.0</TargetFramework>
  </PropertyGroup>
  <ItemGroup>
    <PackageReference Include="Microsoft.Data.Sqlite.Core" Version="10.0.0" />
    <PackageReference Include="SQLitePCLRaw.bundle_e_sqlcipher" Version="2.1.11" />
  </ItemGroup>
</Project>
""", encoding="utf8")
    (folder / "Program.cs").write_text("""
using System;
using Microsoft.Data.Sqlite;
SQLitePCL.Batteries_V2.Init();
Console.InputEncoding = System.Text.Encoding.UTF8;
using var output = new SqliteConnection(new SqliteConnectionStringBuilder {
    DataSource=args[0], Password=Console.ReadLine(), Pooling=false }.ToString());
output.Open();
using var insert = output.CreateCommand();
insert.CommandText = Console.In.ReadToEnd();
insert.ExecuteNonQuery();
""", encoding="utf8")
    run(["dotnet", "build", "-p:NuGetAudit=false", "-clp:ErrorsOnly"], cwd=folder, check=True)
    return temp, folder / "bin/Debug/net10.0/Fixture.dll"


def make(path, password, sql=""):
    path = Path(path).resolve()
    if path.exists():
        raise FileExistsError(path)
    if not password or "\n" in password or "\r" in password:
        raise ValueError("Expected a nonempty, single-line fixture password")
    _, generator = _generator()
    run(["dotnet", generator, path], input=password + "\n" + SCHEMA + SEED + sql, encoding="utf8", check=True)
    with path.open("rb") as stream:
        return hashlib.file_digest(stream, "sha256").hexdigest().upper()
