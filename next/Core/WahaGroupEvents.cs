using System.Globalization;
using System.Net.WebSockets;
using System.Text.Json;
using System.Threading.Channels;

namespace Nexus;

internal sealed partial class WahaClient
{
    internal sealed record GroupChange(string Id,string Group,string Kind,string Stamp,GroupMember Member);

    internal Task VerifyMonitor(string me,CancellationToken token)=>Read(async ct=>{
        await RequireSameSession(me,ct).ConfigureAwait(false);
        return true;
    },token);

    internal abstract class EventStream(params string[] topics)
    {
        public volatile string Status="connecting";
        public volatile int Interruptions,Skipped;
        public volatile Failure? Error;

        protected abstract Task Receive(JsonElement payload,string me,CancellationToken token);
        protected virtual void Reconnected() {}

        protected async Task Listen(WahaClient client,string me,CancellationToken token)
        {
            // WAHA WebSocketAuth reads x-api-key from the handshake query only.
            // Use the verified loopback endpoint directly. Never log its URI.
            var endpoint=$"ws://127.0.0.1:{client.http.BaseAddress!.Port}/ws?session={client.session}&events={string.Join("&events=",topics)}";
            if(client.http.DefaultRequestHeaders.TryGetValues("X-Api-Key",out var keys))
                endpoint+="&x-api-key="+Uri.EscapeDataString(keys.Single());
            using var transport=new HttpMessageInvoker(new SocketsHttpHandler {
                AllowAutoRedirect=false,UseCookies=false,UseProxy=false,ActivityHeadersPropagator=null
            });
            var buffer=new byte[512*1024];
            int backoff=2;
            try
            {
                while(!token.IsCancellationRequested)
                {
                    using var socket=new ClientWebSocket();
                    socket.Options.KeepAliveInterval=TimeSpan.FromSeconds(20);
                    socket.Options.KeepAliveTimeout=TimeSpan.FromSeconds(10);
                    socket.Options.CollectHttpResponseDetails=true;
                    var start=Environment.TickCount64;
                    try
                    {
                        await client.VerifyMonitor(me,token).ConfigureAwait(false);
                        using(var timeout=CancellationTokenSource.CreateLinkedTokenSource(token))
                        {
                            timeout.CancelAfter(TimeSpan.FromSeconds(10));
                            await socket.ConnectAsync(new Uri(endpoint),transport,timeout.Token).ConfigureAwait(false);
                        }
                        Status="live";
                        if(Interruptions>0)Reconnected();
                        while(true)
                        {
                            int length=0;
                            ValueWebSocketReceiveResult packet;
                            do
                            {
                                if(length==buffer.Length)throw new WebSocketException();
                                packet=await socket.ReceiveAsync(buffer.AsMemory(length),token).ConfigureAwait(false);
                                length+=packet.Count;
                            }while(!packet.EndOfMessage);
                            if(packet.MessageType==WebSocketMessageType.Close)break;
                            if(packet.MessageType!=WebSocketMessageType.Text){Skipped++;continue;}
                            try
                            {
                                using var body=JsonDocument.Parse(buffer.AsMemory(0,length));
                                var root=body.RootElement;
                                if(!topics.Contains(Text(root,"event")))continue;
                                if(Text(root,"session")!=client.session || Address(Field(Field(root,"me"),"id")).Phone!=me)
                                    throw IdentityChanged();
                                await Receive(root,me,token).ConfigureAwait(false);
                            }
                            catch(JsonException){Skipped++;}
                        }
                    }
                    catch(Exception ex) when(ex is Transient or WebSocketException or IOException or HttpRequestException or OperationCanceledException)
                    {
                        token.ThrowIfCancellationRequested();
                    }
                    if(socket.CloseStatus==WebSocketCloseStatus.PolicyViolation || (int)socket.HttpStatusCode is >=300 and <500 and not (408 or 429))
                    {
                        Status="unavailable";
                        return;
                    }
                    socket.Abort();
                    Interruptions++;
                    Status="retrying";
                    if(Environment.TickCount64-start>=60000)backoff=2;
                    await Task.Delay(TimeSpan.FromSeconds(backoff),token).ConfigureAwait(false);
                    backoff=Math.Min(60,backoff*2);
                }
            }
            catch(OperationCanceledException) when(token.IsCancellationRequested){}
            catch(Failure ex){Error=ex;}
            catch(Exception){Status="unavailable";}
        }

    }

    // Never import socket message bodies. An emoji must match an original on an authorized HTTP page.
    internal sealed class MessageStream : EventStream
    {
        readonly Lock gate=new();
        Dictionary<string,HashSet<string>>? changes;
        bool restored;
        readonly Dictionary<(string Id,bool Mine),(Reaction Value,long Until)> reactions=[];
        public volatile bool Pending;
        public MessageStream(WahaClient client,string me,CancellationToken token):base(
            "message.any","message.edited","message.revoked","message.reaction","message.ack")
        {
            client.stream=this;
            _=Listen(client,me,token);
        }

        internal void Append(Message row,ref List<Reaction>? values)
        {
            lock(gate)
            {
                if(reactions.Count==0)return;
                foreach(bool mine in new[]{false,true})
                    if(reactions.TryGetValue((row.Id,mine),out var item) && item.Until>Environment.TickCount64 &&
                        item.Value.At>=row.At*1000)(values??=[]).Add(item.Value);
            }
        }

        public Dictionary<string,HashSet<string>>? TakeChanges(out bool reconnected)
        {
            lock(gate)
            {
                reconnected=restored;
                restored=false;
                Pending=false;
                var peers=changes;
                changes=null;
                return peers;
            }
        }

        protected override void Reconnected()
        {
            lock(gate)
            {
                reactions.Clear();
                restored=Pending=true;
            }
        }

        void Hint(string peer,string id)
        {
            Pending=true;
            if(!(changes??=[]).TryGetValue(peer,out var ids))
            {
                if(changes.Count>=128)return;
                changes[peer]=ids=[];
            }
            // An empty target keeps the short fallback even alongside named changes.
            if(ids.Count<128)ids.Add(id);
        }

        protected override Task Receive(JsonElement root,string me,CancellationToken token)
        {
            var topic=Text(root,"event");
            var payload=Field(root,"payload");
            if(topic=="message.reaction")
            {
                if(ReactionEvent(payload,me) is not {} e)return Task.CompletedTask;
                var value=e.Value;
                var key=(e.Id,value.Mine);
                lock(gate)
                {
                    if(reactions.TryGetValue(key,out var old) &&
                        (old.Value.At>value.At || old.Value.At==value.At && value.Emoji!=""))return Task.CompletedTask;
                    if(reactions.Count>=256)reactions.Remove(reactions.Keys.First());
                    reactions[key]=(value,Environment.TickCount64+30000);
                    Hint(e.Peer,e.Id);
                }
            }
            else if(topic!="message.any")
            {
                bool revoke=topic=="message.revoked",ack=topic=="message.ack";
                var row=revoke?Field(payload,"after"):payload;
                if(!Present(row))row=Field(payload,"before");
                bool mine=Field(row,"fromMe").ValueKind==JsonValueKind.True;
                if(ack && (!mine || DeliveryAck(row)==null))return Task.CompletedTask;
                var peer=Address(Field(row,mine && Present(Field(row,"to"))?"to":"from")).Phone;
                if(peer=="" || peer==me)return Task.CompletedTask;
                var reference=revoke?Field(Field(row,"_data"),"protocolMessageKey"):default;
                var identity=MessageIdentity(row,me,peer,reference:reference,revoked:revoke,ackHint:ack);
                if(identity.Id=="")return Task.CompletedTask;
                // Edit/revoke envelopes can have their own ID. A missing target only wakes a short scan.
                string target=Text(payload,revoke?"revokedMessageId":"editedMessageId");
                string id=ack || Present(reference) || revoke && !Present(Field(payload,"after"))
                    ?identity.Id:DirectClient.Key(peer,identity.FromMe,target);
                lock(gate)Hint(peer,DirectClient.ReferenceKey("wa:"+id,peer,identity.FromMe)!=null?id:"");
            }
            else Pending=true;
            return Task.CompletedTask;
        }
    }

    internal sealed class ParticipantStream : EventStream
    {
        readonly Channel<GroupChange> queue=Channel.CreateBounded<GroupChange>(256);
        public ChannelReader<GroupChange> Reader=>queue.Reader;

        public ParticipantStream(WahaClient client,string me,CancellationToken token):base("group.v2.participants")
            =>_=Listen(client,me,token);

        protected override async Task Receive(JsonElement root,string me,CancellationToken token)
        {
            var payload=Field(root,"payload");
            var kind=Text(payload,"type");
            if(kind is not ("join" or "leave"))return;
            var group=GroupAddress(Field(Field(payload,"group"),"id"));
            var participants=Field(payload,"participants");
            var id=Text(root,"id");
            var at=Seconds(Field(payload,"timestamp"));
            if(id.Length is 0 or >128 || at==0 || !GroupsCatalog.GroupId(group) ||
               participants.ValueKind!=JsonValueKind.Array || participants.GetArrayLength() is 0 or >10000)
            {Skipped++;return;}
            var stamp=DateTimeOffset.FromUnixTimeSeconds(at).LocalDateTime.ToString("yyyy-MM-dd HH:mm:ss",CultureInfo.InvariantCulture);
            var ownLid=GroupAddress(Field(Field(root,"me"),"lid"));
            foreach(var item in participants.EnumerateArray())
            {
                var member=ParseGroupMember(item,me,kind=="leave");
                if(member==null || member.identity==ownLid){Skipped++;continue;}
                await queue.Writer.WriteAsync(new(id,group,kind,stamp,member),token).ConfigureAwait(false);
            }
        }
    }
}
