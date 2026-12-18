using Microsoft.Data.Sqlite;

namespace Nexus;

internal sealed partial class DeviceImport
{
    sealed partial class Job
    {
        bool portraits,profileNames,portraitsChanged;
        int portraitSource;
        string portraitCursor="";
        long portraitThread=long.MaxValue;
        int portraitsSaved,namesSaved;
        long newestThread=-1,nextThreadCheck;
        long nextPortrait,notifyPortraits;
        readonly Queue<string> recentPortraits=new(),olderPortraits=new();
        readonly HashSet<string> queuedPortraits=new(StringComparer.Ordinal);
        readonly Dictionary<string,(long Until,bool Pending)> attemptedPortraits=new(StringComparer.Ordinal);
        sealed record PortraitQuery(Workspace.PortraitTarget Target,int Approval,
            CancellationTokenSource Stop,Task<(string Name,string Photo)> Response);
        PortraitQuery? portraitQuery;

        void QueuePortrait(string peer,bool older=false)
        {
            if(!portraits && !profileNames || peer==phone || !ValidPhone(peer) || contact!=null && peer!=contact.Phone ||
                known!=null && !known.ContainsKey(peer) || queuedPortraits.Count>=10000 ||
                attemptedPortraits.GetValueOrDefault(peer).Until>Environment.TickCount64 || !queuedPortraits.Add(peer))return;
            (older?olderPortraits:recentPortraits).Enqueue(peer);
        }

        // Backfill chats already on this device, including directory-only conversations.
        // Do not download the address book or walk customers who have no conversation.
        void LoadPortraits(ModuleDb sql)
        {
            // Advance one indexed page at a time. A long list of cached or
            // locked chats must not hide later ones or stall the first live packet.
            const int page=128;
            if(contact!=null){QueuePortrait(contact.Phone);portraitSource=3;return;}
            if(!portraits)portraitSource=2;
            if(portraitSource<2)
            {
                var peers=sql.Rows(portraitSource==0?"""
                    SELECT phone FROM as_pending INDEXED BY as_waiting
                    WHERE account=$p0 AND message IS NULL AND phone>$p1 GROUP BY phone ORDER BY phone LIMIT $p2
                    """:$"""
                    SELECT w.phone {Workspace.DirectoryRows} AND w.account=$p0 AND w.key>'directory:'||$p1
                    ORDER BY w.key LIMIT $p2
                    """,r=>r.GetString(0),Account,portraitCursor,page);
                foreach(string peer in peers)QueuePortrait(peer,true);
                if(peers.Count<page){portraitSource++;portraitCursor="";}
                else portraitCursor=peers[^1];
                return;
            }
            var rows=sql.Rows("""
                SELECT t.id,c.phone FROM ws_thread t JOIN ws_customer c ON c.id=t.customer
                WHERE t.account=$p0 AND t.id<$p1 AND c.archived=0 AND c.phone<>''
                  AND (($p3 AND c.avatar IS NULL) OR ($p4 AND c.name IN ('',c.phone)))
                ORDER BY t.id DESC LIMIT $p2
                """,r=>(Id:r.GetInt64(0),Phone:r.GetString(1)),Account,portraitThread,page,portraits,profileNames);
            foreach(var row in rows)QueuePortrait(row.Phone,true);
            if(rows.Count<page)portraitSource++;
            else portraitThread=rows[^1].Id;
        }

        // A CRM edit can link a waiting chat without another packet from the phone.
        // Scan only threads created since the initial backfill, in bounded pages.
        void NewlyLinked(ModuleDb sql,long now)
        {
            nextThreadCheck=now+2000;
            long latest=sql.Id("SELECT coalesce(max(id),0) FROM ws_thread");
            if(newestThread<0 || latest<=newestThread){newestThread=latest;return;}
            const int page=128;
            var rows=sql.Rows("""
                SELECT t.id,c.phone FROM ws_thread t JOIN ws_customer c ON c.id=t.customer
                WHERE t.id>$p0 AND t.id<=$p1 AND t.account=$p2 AND c.archived=0 AND c.name IN ('',c.phone)
                ORDER BY t.id LIMIT $p3
                """,r=>(Id:r.GetInt64(0),Phone:r.GetString(1)),newestThread,latest,Account,page);
            foreach(var row in rows)
            {
                // A pending portrait lookup did not request the new customer's name.
                if(attemptedPortraits.GetValueOrDefault(row.Phone).Pending)attemptedPortraits.Remove(row.Phone);
                QueuePortrait(row.Phone);
            }
            newestThread=rows.Count<page?latest:rows[^1].Id;
        }

        Workspace.PortraitTarget? Target(ModuleDb sql,string peer) =>
            Allowed(sql,peer)?Workspace.MissingConversationPortrait(sql,Account,peer,
                portraits && Assistant.CanReceiveMedia(sql,Account,peer),profileNames):null;

        Task<(string Name,string Photo)> ReadPortrait(Workspace.PortraitTarget target,CancellationToken token) =>
            direct!=null ? direct.CaptureProfile(target.Peer,target.Name,target.Photo,token) :
                client!.VerifiedProfile(phone,target.Peer,target.Photo,token,publicNameOnly:true);

        void CancelPortrait()
        {
            if(portraitQuery is not {} query)return;
            portraitQuery=null;
            query.Stop.Cancel();
            query.Stop.Dispose();
        }

        bool PortraitReady=>phase is "online" or "syncing" or "waiting" &&
            (direct==null || direct is {Status:"WORKING",ContactsReady:true});

        void ReceivePortrait(SqliteConnection db,PortraitQuery query)
        {
            portraitQuery=null;
            using var stop=query.Stop;
            (string Name,string Photo) result;
            try { result=query.Response.GetAwaiter().GetResult(); }
            catch(WahaClient.IdentityMismatch){throw;}
            catch(WahaClient.Throttled){nextPortrait=Environment.TickCount64+60000;return;}
            catch(Exception ex) when(ex is OperationCanceledException or InvalidOperationException or
                IOException or ArgumentException or FormatException){return;}
            string photo=query.Target.Photo?result.Photo:"",name=query.Target.Name?result.Name:"";
            if(photo=="" && name=="" || stop.IsCancellationRequested || !PortraitReady || query.Approval!=ApprovalVersion)return;
            using var tx=db.BeginTransaction();
            var sql=new ModuleDb(db,tx);
            Validate(sql);
            string peer=query.Target.Peer;
            var current=Target(sql,peer);
            if(current!=query.Target)
            {
                // If an unmatched number became a customer during the lookup, fetch
                // again under the new owner instead of accepting a stale response.
                if(current!=null && query.Target.Customer==0 && current.Customer!=0)
                {
                    attemptedPortraits.Remove(peer);
                    QueuePortrait(peer);
                }
                return;
            }
            Workspace.SaveConversationPortrait(sql,Account,access.Generation,current,photo,name);
            if(query.Approval!=ApprovalVersion || !PortraitReady)return;
            tx.Commit();
            if(photo!="")portraitsSaved++;
            if(name!="")namesSaved++;
            portraitsChanged=true;
        }

        // One bounded lookup per assistant, separate from sending, receiving and
        // the user's manual photo preview. The pump never waits for a network read.
        public void PollPortraits(SqliteConnection db)
        {
            if(!portraits && !profileNames)return;
            var now=Environment.TickCount64;
            if(portraitQuery is {} query)
            {
                if(!PortraitReady || query.Approval!=ApprovalVersion)
                {
                    CancelPortrait();
                    attemptedPortraits.Remove(query.Target.Peer);
                    QueuePortrait(query.Target.Peer);
                }
                else if(query.Response.IsCompleted)ReceivePortrait(db,query);
            }
            if(portraitsChanged && now>=notifyPortraits)
            {
                Committed=true;
                portraitsChanged=false;
                notifyPortraits=now+3000;
            }
            bool checkLinks=profileNames && now>=nextThreadCheck && queuedPortraits.Count<=9800;
            if(portraitQuery!=null || !PortraitReady || now<nextPortrait ||
                !checkLinks && portraitSource==3 && queuedPortraits.Count==0)return;
            var sql=new ModuleDb(db);
            Validate(sql);
            if(checkLinks)NewlyLinked(sql,now);
            if(portraitSource<3 && queuedPortraits.Count==0)LoadPortraits(sql);
            using var commands=sql.ReuseCommands();
            while(recentPortraits.TryDequeue(out string? peer) || olderPortraits.TryDequeue(out peer))
            {
                queuedPortraits.Remove(peer);
                if(Target(sql,peer) is {} target)
                {
                    if(attemptedPortraits.Count>=20000)attemptedPortraits.Clear();
                    attemptedPortraits[peer]=(Environment.TickCount64+30*60*1000,target.Customer==0);
                    var stop=CancellationTokenSource.CreateLinkedTokenSource(cancel.Token);
                    stop.CancelAfter(TimeSpan.FromSeconds(25));
                    portraitQuery=new(target,ApprovalVersion,stop,ReadPortrait(target,stop.Token));
                    nextPortrait=Environment.TickCount64+500;
                    return;
                }
                if(Environment.TickCount64>=now+12)return;
            }
        }
    }
}
