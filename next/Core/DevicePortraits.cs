using Microsoft.Data.Sqlite;

namespace Nexus;

internal sealed partial class DeviceImport
{
    sealed partial class Job
    {
        bool portraits,portraitsChanged;
        int portraitSource;
        string portraitCursor="";
        long portraitThread=long.MaxValue;
        int portraitsSaved;
        long nextPortrait,notifyPortraits;
        readonly Queue<string> recentPortraits=new(),olderPortraits=new();
        readonly HashSet<string> queuedPortraits=new(StringComparer.Ordinal);
        readonly Dictionary<string,long> attemptedPortraits=new(StringComparer.Ordinal);
        sealed record PortraitQuery(Workspace.PortraitTarget Target,int Approval,
            CancellationTokenSource Stop,Task<string> Response);
        PortraitQuery? portraitQuery;

        void QueuePortrait(string peer,bool older=false)
        {
            if(!portraits || peer==phone || !ValidPhone(peer) || contact!=null && peer!=contact.Phone ||
                known!=null && !known.ContainsKey(peer) || queuedPortraits.Count>=10000 ||
                attemptedPortraits.GetValueOrDefault(peer)>Environment.TickCount64 || !queuedPortraits.Add(peer))return;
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
                WHERE t.account=$p0 AND t.id<$p1 AND c.archived=0 AND c.phone<>'' AND c.avatar IS NULL
                ORDER BY t.id DESC LIMIT $p2
                """,r=>(Id:r.GetInt64(0),Phone:r.GetString(1)),Account,portraitThread,page);
            foreach(var row in rows)QueuePortrait(row.Phone,true);
            if(rows.Count<page)portraitSource++;
            else portraitThread=rows[^1].Id;
        }

        async Task<string> ReadPortrait(string peer,CancellationToken token) =>
            direct!=null ? await direct.CapturePortrait(peer,token).ConfigureAwait(false) :
                (await client!.VerifiedProfile(phone,peer,true,token).ConfigureAwait(false)).Photo;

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
            string photo;
            try { photo=query.Response.GetAwaiter().GetResult(); }
            catch(WahaClient.IdentityMismatch){throw;}
            catch(WahaClient.Throttled){nextPortrait=Environment.TickCount64+60000;return;}
            catch(Exception ex) when(ex is OperationCanceledException or InvalidOperationException or
                IOException or ArgumentException or FormatException){return;}
            if(photo=="" || stop.IsCancellationRequested || !PortraitReady || query.Approval!=ApprovalVersion)return;
            using var tx=db.BeginTransaction();
            var sql=new ModuleDb(db,tx);
            Validate(sql);
            string peer=query.Target.Peer;
            if(!Allowed(sql,peer) || !Assistant.CanReceiveMedia(sql,Account,peer))return;
            var current=Workspace.MissingConversationPortrait(sql,Account,peer);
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
            Workspace.SaveConversationPortrait(sql,Account,access.Generation,current,photo);
            if(query.Approval!=ApprovalVersion || !PortraitReady)return;
            tx.Commit();
            portraitsSaved++;
            portraitsChanged=true;
        }

        // One bounded lookup per assistant, separate from sending, receiving and
        // the user's manual photo preview. The pump never waits for a network read.
        public void PollPortraits(SqliteConnection db)
        {
            if(!portraits)return;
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
            if(portraitQuery!=null || !PortraitReady || now<nextPortrait ||
                portraitSource==3 && queuedPortraits.Count==0)return;
            var sql=new ModuleDb(db);
            Validate(sql);
            if(portraitSource<3 && queuedPortraits.Count==0)LoadPortraits(sql);
            using var commands=sql.ReuseCommands();
            while(recentPortraits.TryDequeue(out string? peer) || olderPortraits.TryDequeue(out peer))
            {
                queuedPortraits.Remove(peer);
                if(Allowed(sql,peer) && Assistant.CanReceiveMedia(sql,Account,peer) &&
                    Workspace.MissingConversationPortrait(sql,Account,peer) is {} target)
                {
                    if(attemptedPortraits.Count>=20000)attemptedPortraits.Clear();
                    attemptedPortraits[peer]=Environment.TickCount64+30*60*1000;
                    var stop=CancellationTokenSource.CreateLinkedTokenSource(cancel.Token);
                    stop.CancelAfter(TimeSpan.FromSeconds(25));
                    portraitQuery=new(target,ApprovalVersion,stop,ReadPortrait(peer,stop.Token));
                    nextPortrait=Environment.TickCount64+500;
                    return;
                }
                if(Environment.TickCount64>=now+12)return;
            }
        }
    }
}
