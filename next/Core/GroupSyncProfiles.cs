using Microsoft.Data.Sqlite;
using System.Text.Json;

namespace Nexus;

internal sealed partial class GroupSync
{
    sealed partial class Job
    {
        bool profiles;
        string defaultChannel="";
        int profileNames,profilePhotos,profileChecked,profileSkipped;
        long nextProfile;
        // Give new arrivals and previously unchecked members priority over
        // repeated attempts when a large roster takes longer than the refresh interval.
        long sequence;
        sealed record Candidate(long Attempt,long Order,Groups.Peer Peer);
        readonly SortedSet<Candidate> candidates=new(Comparer<Candidate>.Create((a,b)=>
            (a.Attempt,a.Order).CompareTo((b.Attempt,b.Order))));
        readonly Dictionary<string,long> lastAttempt=new(StringComparer.Ordinal);
        readonly Dictionary<(string Token,string Identity,string Phone),Groups.ProfileTarget> missingNames=new();
        readonly HashSet<string> checkedPhones=new(StringComparer.Ordinal);
        sealed record Lookup(Groups.ProfileTarget Target,string Connection,string Token,
            CancellationTokenSource Stop,Task<(string Name,string Photo)> Response)
        {
            public string HeaderName="";
        }
        Lookup? lookup;
        int ProfilePending=>candidates.Count+(lookup==null?0:1);

        void CancelProfile()
        {
            if(lookup==null)return;
            lookup.Stop.Cancel();
            lookup.Stop.Dispose();
            lookup=null;
        }

        void ResetProfiles()
        {
            CancelProfile();
            candidates.Clear();
            missingNames.Clear();
            checkedPhones.Clear();
            profileNames=profilePhotos=profileChecked=profileSkipped=0;
        }

        // Keep the event and roster paths fast. No image data lives in this queue.
        void EnqueueProfile(int id,string key,WahaClient.GroupMember person,bool recheck=false)
        {
            if(!profiles || person.phone=="" || person.phone==phone || person.identity=="")return;
            if(recheck)checkedPhones.Remove(person.phone);
            if(checkedPhones.Contains(person.phone))return;
            candidates.Add(new(recheck?-1:lastAttempt.GetValueOrDefault(person.phone),++sequence,
                new(id,key,person.identity,person.phone)));
            if(candidates.Count>10000)
            {
                candidates.Remove(candidates.Max!);
                profileSkipped++;
            }
        }

        bool Current(Lookup pending)=>directory.ContainsKey(pending.Target.Peer.Group) &&
            (direct==null || connection==pending.Connection && direct.Connection==connection &&
                watches.GetValueOrDefault(pending.Target.Peer.Group)==pending.Token);

        void ReceiveProfile(SqliteConnection db,Lookup pending)
        {
            lookup=null;
            using var stop=pending.Stop;
            profileChecked++;
            (string Name,string Photo) card;
            try { card=pending.Response.GetAwaiter().GetResult(); }
            catch(WahaClient.IdentityMismatch){throw;}
            catch(WahaClient.Throttled)
            {
                // Do not keep probing a busy service. Roster and event handling remain independent.
                nextProfile=Environment.TickCount64+60000;
                profileSkipped+=candidates.Count+1;
                candidates.Clear();
                return;
            }
            catch(Exception ex) when(ex is InvalidOperationException or OperationCanceledException or
                IOException or ArgumentException or FormatException)
            {
                profileSkipped++;
                return;
            }
            if(stop.IsCancellationRequested || !Current(pending)){profileSkipped++;return;}
            if(direct!=null && pending.Target.Name && card.Name=="")
            {
                card.Name=pending.HeaderName;
                if(card.Name=="" && missingNames.Count<10000)
                    missingNames[(pending.Token,pending.Target.Peer.Identity,pending.Target.Peer.Phone)]=pending.Target;
            }
            if(card==("","")){profileSkipped++;return;}
            using var tx=db.BeginTransaction();
            var sql=new ModuleDb(db,tx);
            Validate(sql);
            var filled=Groups.CompleteProfile(sql,pending.Target,card.Name,card.Photo);
            if(!Current(pending) || !filled.Name && !filled.Photo){profileSkipped++;return;}
            tx.Commit();
            if(filled.Name)profileNames++;
            if(filled.Photo)profilePhotos++;
            Committed=true;
        }

        // A nickname can arrive after the avatar. Accept one name only for a
        // previously requested member, scoped to this exact group watch.
        void ReceiveName(SqliteConnection db,JsonElement packet)
        {
            string token=packet.Text("token"),key=packet.Text("jid");
            if(DeviceMember(packet) is not {name:{Length:>0} label} member || watches.GetValueOrDefault(key)!=token)return;
            if(lookup is {Target.Name:true} pending && pending.Token==token && pending.Target.Peer.Identity==member.identity &&
                pending.Target.Peer.Phone==member.phone && pending.Target.Peer.Group==key)
            {
                pending.HeaderName=label;
                return;
            }
            if(!missingNames.Remove((token,member.identity,member.phone),out var original) || original.Peer.Group!=key)return;
            using var tx=db.BeginTransaction();
            var sql=new ModuleDb(db,tx);
            Validate(sql);
            var target=Groups.MissingProfile(sql,original.Peer);
            if(target is not {Name:true} || target.Customer!=original.Customer || target.Member!=original.Member ||
               target.Stamp!=original.Stamp || !Groups.CompleteProfile(sql,target,label,"").Name ||
               direct?.Connection!=connection)return;
            tx.Commit();
            profileNames++;
            Committed=true;
        }

        // The existing desktop pump is the only writer. A slow portrait must not
        // delay a join, a departure, or the private-message receiver.
        void PollProfiles(SqliteConnection db)
        {
            if(lookup is {} pending)
            {
                if(!Current(pending)){CancelProfile();profileSkipped++;}
                else if(pending.Response.IsCompleted)ReceiveProfile(db,pending);
                else return;
            }
            if(nextProfile>Environment.TickCount64 || candidates.Count==0)return;
            var sql=new ModuleDb(db);
            using var batch=sql.ReuseCommands();
            long until=Environment.TickCount64+15;
            while(candidates.Count!=0)
            {
                var candidate=candidates.Min!;
                candidates.Remove(candidate);
                var peer=candidate.Peer;
                if(lastAttempt.Count>=20000)lastAttempt.Clear();
                lastAttempt[peer.Phone]=Environment.TickCount64;
                string token=watches.GetValueOrDefault(peer.Group)??"";
                if(directory.ContainsKey(peer.Group) && !checkedPhones.Contains(peer.Phone) &&
                   (direct==null || token!="" && connection==direct.Connection) &&
                   Groups.MissingProfile(sql,peer) is {} target)
                {
                    checkedPhones.Add(peer.Phone);
                    var stop=CancellationTokenSource.CreateLinkedTokenSource(cancel.Token);
                    stop.CancelAfter(TimeSpan.FromSeconds(25));
                    var task=direct!=null ?
                        direct.GroupProfile(connection,peer.Group,token,peer.Identity,peer.Phone,target.Name,target.Photo,stop.Token) :
                        client!.VerifiedProfile(phone,peer.Phone,target.Photo,stop.Token);
                    lookup=new(target,connection,token,stop,task);
                    nextProfile=Environment.TickCount64+500;
                    return;
                }
                if(Environment.TickCount64>=until)return;
            }
        }
    }
}
