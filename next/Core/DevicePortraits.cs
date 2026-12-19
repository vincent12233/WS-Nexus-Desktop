using Microsoft.Data.Sqlite;

namespace Nexus;

internal sealed partial class DeviceImport
{
    sealed partial class Job
    {
        bool portraits,profileNames,portraitsChanged;
        int waitingSource;
        string waitingCursor="";
        readonly Queue<string> pendingMatches=new();
        long portraitThread=long.MaxValue;
        int portraitsSaved,namesSaved;
        long newestThread=-1,newestHistory=-1,nextThreadCheck;
        long nextPortrait,notifyPortraits;
        readonly Queue<string> recentPortraits=new(),olderPortraits=new();
        readonly HashSet<string> queuedPortraits=new(StringComparer.Ordinal);
        readonly Dictionary<string,(long Until,bool Pending)> attemptedPortraits=new(StringComparer.Ordinal);
        readonly PriorityQueue<(string Peer,long Until,int Attempt),long> portraitRetries=new();
        sealed record PortraitQuery(Workspace.PortraitTarget Target,int Approval,int Attempt,
            CancellationTokenSource Stop,Task<(string Name,string Photo,string Retry)> Response);
        PortraitQuery? portraitQuery;

        void QueuePortrait(string peer,bool older=false)
        {
            if(!portraits && !profileNames || peer==phone || !ValidPhone(peer) || contact!=null && peer!=contact.Phone ||
                known!=null && !known.ContainsKey(peer) || queuedPortraits.Count>=10000 ||
                attemptedPortraits.GetValueOrDefault(peer).Until>Environment.TickCount64 || !queuedPortraits.Add(peer))return;
            (older?olderPortraits:recentPortraits).Enqueue(peer);
        }

        // On each approved login also reconcile waiting rows from an older
        // workspace. This pass is independent of network lookups and does not
        // require permission to read photos or public names.
        void ReconcileWaiting(SqliteConnection db)
        {
            if(waitingSource==2 && pendingMatches.Count==0 || !PortraitReady)return;
            if(pendingMatches.Count==0)
            {
                if(queuedPortraits.Count>9600)return;
                var sql=new ModuleDb(db);
                Validate(sql);
                if(contact!=null)
                {
                    pendingMatches.Enqueue(contact.Phone);
                    waitingSource=2;
                }
                else
                {
                    const int page=128;
                    var peers=Assistant.WaitingPage(sql,Account,waitingSource==1,waitingCursor,page);
                    foreach(var row in peers)
                    {
                        if(row.Phone==phone || !ValidPhone(row.Phone) || known!=null && !known.ContainsKey(row.Phone))continue;
                        if(row.Matched)pendingMatches.Enqueue(row.Phone);
                        else if(portraits)QueuePortrait(row.Phone,true);
                    }
                    if(peers.Count<page){waitingSource++;waitingCursor="";}
                    else waitingCursor=peers[^1].Phone;
                }
            }
            // Revalidate the binding and exact owner under the write lock.
            // Yield to live traffic between phones even after a large import.
            if(!pendingMatches.TryDequeue(out string? peer))return;
            using var tx=db.BeginTransaction();
            var write=new ModuleDb(db,tx);
            Validate(write);
            if(!Allowed(write,peer))return;
            long before=write.Id("SELECT total_changes()");
            Assistant.LinkPending(write,peer,Account);
            bool changed=write.Id("SELECT total_changes()")!=before;
            tx.Commit();
            Committed|=changed;
            QueuePortrait(peer,true);
        }

        // Only backfill existing chats, never the entire customer center.
        void LoadPortraits(ModuleDb sql)
        {
            const int page=128;
            if(contact!=null){portraitThread=0;return;}
            var rows=sql.Rows("""
                SELECT t.id,c.phone FROM ws_thread t JOIN ws_customer c ON c.id=t.customer
                WHERE t.account=$p0 AND t.id<$p1 AND c.archived=0 AND c.phone<>''
                  AND (($p3 AND c.avatar IS NULL) OR ($p4 AND c.name IN ('',c.phone)))
                ORDER BY t.id DESC LIMIT $p2
                """,r=>(Id:r.GetInt64(0),Phone:r.GetString(1)),Account,portraitThread,page,portraits,profileNames);
            foreach(var row in rows)QueuePortrait(row.Phone,true);
            if(rows.Count<page)portraitThread=0;
            else portraitThread=rows[^1].Id;
        }

        // Initial backfill covers older rows. Later matches can reuse an existing
        // thread, so also follow CRM restores, merges, phone edits and unlocks.
        // Read bounded ID ranges, never a full profile scan per online assistant.
        void NewlyLinked(ModuleDb sql,long now)
        {
            long latest=sql.Id("SELECT coalesce(max(id),0) FROM ws_thread");
            long history=sql.Id("SELECT coalesce(max(id),0) FROM crm_history");
            if(newestThread<0 || newestThread>latest)newestThread=latest;
            if(newestHistory<0 || newestHistory>history)newestHistory=history;
            const int page=256;
            long through=Math.Min(latest,newestThread+page),end=Math.Min(history,newestHistory+page);
            nextThreadCheck=now+(through<latest || end<history?200:2000);
            if(newestThread==through && newestHistory==end)return;
            var rows=sql.Rows("""
                WITH changed(customer,edited) AS (
                    SELECT customer,0 FROM ws_thread WHERE id>$p0 AND id<=$p1 AND account=$p4
                    UNION ALL
                    SELECT customer,1 FROM crm_history WHERE id>$p2 AND id<=$p3 AND
                        (verb='恢复客户' OR verb GLOB '合并封存客户 *' OR CASE WHEN json_valid(detail) THEN
                            detail->>'$.locked[1]'='0' OR detail->>'$.phone[1]'<>'' END)
                )
                SELECT c.phone,min(x.edited) FROM changed x JOIN ws_customer c ON c.id=x.customer
                JOIN ws_thread t ON t.customer=c.id AND t.account=$p4
                WHERE c.archived=0 AND c.phone<>'' AND (($p5 AND c.avatar IS NULL) OR ($p6 AND c.name IN ('',c.phone)))
                GROUP BY c.phone
                """,r=>(Phone:r.GetString(0),Edited:r.GetBoolean(1)),newestThread,through,newestHistory,end,Account,portraits,profileNames);
            foreach(var row in rows)
            {
                // Don't let a pending lookup's cooldown suppress an authorized
                // name or photo fetch for the newly matched customer.
                if(row.Edited || attemptedPortraits.GetValueOrDefault(row.Phone).Pending)attemptedPortraits.Remove(row.Phone);
                QueuePortrait(row.Phone);
            }
            newestThread=through;
            newestHistory=end;
        }

        Workspace.PortraitTarget? Target(ModuleDb sql,string peer) =>
            Allowed(sql,peer)?Workspace.MissingConversationPortrait(sql,Account,peer,
                portraits && Assistant.CanReceiveMedia(sql,Account,peer),profileNames):null;

        async Task<(string Name,string Photo,string Retry)> ReadPortrait(Workspace.PortraitTarget target,CancellationToken token)
        {
            if(direct!=null)return await direct.CaptureProfile(target.Peer,target.Name,target.Photo,token).ConfigureAwait(false);
            var result=await client!.VerifiedProfile(phone,target.Peer,target.Photo,token,publicNameOnly:true).ConfigureAwait(false);
            return (result.Name,result.Photo,"");
        }

        void CancelPortrait()
        {
            if(portraitQuery is not {} query)return;
            portraitQuery=null;
            query.Stop.Cancel();
            query.Stop.Dispose();
        }

        bool PortraitReady=>phase is "online" or "syncing" or "waiting" &&
            (direct==null || direct is {Status:"WORKING",ContactsReady:true});

        // Retry only transport failures. A hidden image, a rejected identity or
        // a malformed response is not a reason to keep querying the contact.
        void RetryPortrait(PortraitQuery query,bool throttled=false)
        {
            long now=Environment.TickCount64;
            if(throttled)nextPortrait=now+60000;
            if(query.Attempt>=2 || portraitRetries.Count>=10000 || query.Approval!=ApprovalVersion)return;
            string peer=query.Target.Peer;
            if(attemptedPortraits.TryGetValue(peer,out var attempt))
                portraitRetries.Enqueue((peer,attempt.Until,query.Attempt+1),now+(throttled || query.Attempt>0?60000:5000));
        }

        void ReceivePortrait(SqliteConnection db,PortraitQuery query)
        {
            portraitQuery=null;
            using var stop=query.Stop;
            (string Name,string Photo,string Retry) result;
            try { result=query.Response.GetAwaiter().GetResult(); }
            catch(WahaClient.IdentityMismatch){throw;}
            catch(Exception ex) when(ex is OperationCanceledException or IOException or WahaClient.Transient)
            {
                RetryPortrait(query,ex is WahaClient.Throttled);
                return;
            }
            catch(Exception ex) when(ex is InvalidOperationException or ArgumentException or FormatException){return;}
            if(result.Retry!="")RetryPortrait(query,result.Retry=="limited");
            string photo=query.Target.Photo?result.Photo:"",name=query.Target.Name?result.Name:"";
            if(photo=="" && name=="" || stop.IsCancellationRequested || !PortraitReady || query.Approval!=ApprovalVersion)return;
            using var tx=db.BeginTransaction();
            var sql=new ModuleDb(db,tx);
            Validate(sql);
            string peer=query.Target.Peer;
            var current=Target(sql,peer);
            if(current!=query.Target)
            {
                // Never reuse a stale reply. A concurrent edit can leave just one
                // missing field, or another assistant may have filled the other.
                if(current!=null && current.Customer!=0 && (query.Target.Customer==0 ||
                    current.Customer==query.Target.Customer && current.Thread==query.Target.Thread))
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
        public void PollCustomers(SqliteConnection db)
        {
            if(access.IsSeat)return;
            if(access.Archive)ReconcileWaiting(db);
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
            bool checkLinks=now>=nextThreadCheck && queuedPortraits.Count<=9400;
            bool retry=portraitRetries.TryPeek(out _,out long due) && due<=now;
            if(portraitQuery!=null || !PortraitReady || now<nextPortrait ||
                !checkLinks && !retry && portraitThread==0 && queuedPortraits.Count==0)return;
            var sql=new ModuleDb(db);
            Validate(sql);
            if(checkLinks)NewlyLinked(sql,now);
            if(portraitThread>0 && queuedPortraits.Count==0)LoadPortraits(sql);
            using var commands=sql.ReuseCommands();
            while(Environment.TickCount64<now+12)
            {
                int attempt=0;
                if(recentPortraits.TryDequeue(out string? peer))queuedPortraits.Remove(peer);
                else if(portraitRetries.TryPeek(out var next,out due) && due<=now)
                {
                    portraitRetries.Dequeue();
                    if(attemptedPortraits.GetValueOrDefault(next.Peer).Until!=next.Until)continue;
                    peer=next.Peer;
                    attempt=next.Attempt;
                }
                else if(olderPortraits.TryDequeue(out peer))queuedPortraits.Remove(peer);
                else return;
                if(Target(sql,peer) is {} target)
                {
                    if(attemptedPortraits.Count>=20000)attemptedPortraits.Clear();
                    attemptedPortraits[peer]=(Environment.TickCount64+30*60*1000,target.Customer==0);
                    var stop=CancellationTokenSource.CreateLinkedTokenSource(cancel.Token);
                    stop.CancelAfter(TimeSpan.FromSeconds(25));
                    portraitQuery=new(target,ApprovalVersion,attempt,stop,ReadPortrait(target,stop.Token));
                    nextPortrait=Environment.TickCount64+500;
                    return;
                }
            }
        }
    }
}
