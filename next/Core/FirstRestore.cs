using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace Nexus;

public static partial class Maintenance
{
    // Cleanup must never turn a committed restore into a reported failure.
    private static void RemoveTemporaryCopy(string path)
    {
        try { File.Delete(path); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    // Only available on a desktop with no workspace. The source remains encrypted on disk.
    internal sealed class FirstRestore
    {
        string? stage, preview, digest;
        SqliteConnection? source;

        internal void Cancel()
        {
            source?.Dispose();
            source=null;
            if (stage!=null) RemoveTemporaryCopy(stage);
            stage=preview=digest=null;
        }

        internal object Run(string file, JsonElement args)
        {
            var op=args.Text("op");
            if (op=="cancel") { Cancel(); return new {}; }
            try
            {
                if (File.Exists(file)) throw new InvalidOperationException("本机已有资料库，未覆盖。请返回解锁工作区。");
                return op switch {
                    "chunk"=>Append(file,args),
                    "preview"=>Inspect(args),
                    "create"=>Create(file,args),
                    _=>throw new ArgumentException("请重新选择备份。")
                };
            }
            catch (SqliteException e) when (e.SqliteErrorCode==26)
            {
                Cancel();
                throw new InvalidDataException("无法打开备份，请核对原密码或换机口令及文件完整性。");
            }
            catch { Cancel(); throw; }
        }

        object Append(string file,JsonElement args)
        {
            long offset=args.GetProperty("offset").GetInt64();
            var bytes=Convert.FromBase64String(args.Text("data",1024*1024));
            if (offset==0)
            {
                Cancel();
                if (bytes.Length<512 || bytes.AsSpan().StartsWith("SQLite format 3"u8))
                    throw new InvalidDataException("只接受 WS Nexus 的加密快照或换机包。");
                Directory.CreateDirectory(Path.GetDirectoryName(file)!);
                stage=file+"."+Guid.NewGuid().ToString("N")+".part";
            }
            if (stage==null || bytes.Length==0 || source!=null) throw new InvalidDataException("请重新选择备份。");
            using var output=File.Open(stage,offset==0?FileMode.CreateNew:FileMode.Open,FileAccess.Write,FileShare.None);
            if (output.Length!=offset) throw new InvalidDataException("文件读取顺序不一致，请重新选择备份。");
            output.Position=offset;
            output.Write(bytes);
            return new {offset=output.Position};
        }

        object Inspect(JsonElement args)
        {
            if (stage==null || source!=null) throw new InvalidOperationException("请先选择完整备份。");
            string name=args.Text("snapshot");
            bool snapshot=name.Length>0;
            if (HasSidecar(stage)) throw new InvalidDataException("备份存在附加日志，请重新选择原始文件。");
            digest=HashFile(stage);
            var parts=name.Split('-');
            if (snapshot ? parts.Length!=4 || parts[2]!=digest || parts[1] is not ("auto" or "manual" or "before" or "reset")
                         : args.Text("digest",64).ToUpperInvariant()!=digest)
                throw new InvalidDataException(snapshot?"快照不完整或已改名，请选择原始文件。":"请核对原设备提供的 SHA-256，摘要不匹配。");
            var key=args.GetProperty("password").GetString()??"";
            DesktopSession.ValidatePassword(key);
            source=Open(stage,key,true);
            var sql=new ModuleDb(source);
            var version=ValidateBackup(sql,DesktopSession.SchemaVersion,CurrentSchema.Value);
            if (snapshot && Owner(source,Folder(sql)).Mark(name[..name.LastIndexOf('-')])!=parts[3])
                throw new InvalidDataException("无法核实快照来源，请保留原文件名。");
            preview=Guid.NewGuid().ToString("N");
            return new {preview,origin=Origin(sql),version,summary=Summary(sql)};
        }

        object Create(string file,JsonElement args)
        {
            if (stage==null || source==null || preview!=args.Text("preview") || !args.Flag("confirm") ||
                HasSidecar(stage) || HashFile(stage)!=digest) throw new InvalidOperationException("备份或预览已变更，请重新核对。");
            var password=args.GetProperty("password").GetString()??"";
            DesktopSession.ValidatePassword(password);
            string target=file+"."+Guid.NewGuid().ToString("N")+".part";
            try
            {
                using (var dest=Open(target,password))
                {
                    Copy(source,dest);
                    var sql=new ModuleDb(dest);
                    var version=sql.Id("PRAGMA user_version");
                    var upgrade=DesktopSession.Upgrade(version);
                    if (upgrade.Length>0) sql.Exec(upgrade);
                    PrepareForTransfer(dest,version);
                }
                using (var check=Open(target,password,true))
                {
                    var sql=new ModuleDb(check);
                    ValidateInstalled(sql);
                    if (!Valid(sql)) throw new InvalidDataException("新库完整性检查失败，未创建资料库。");
                }
                // Publish only after a real reopen with the new password. Never replace another window's work.
                File.Move(target,file);
                return new {created=true};
            }
            finally {RemoveTemporaryCopy(target); Cancel();}
        }
    }
}
