using System.Buffers.Binary;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text;

namespace PhotoRelay;

// A deliberately small IPv4 mDNS responder for exactly one random host name.
// It never advertises the pairing URL, secret, user name or Windows computer name.
internal sealed class LocalName : IDisposable
{
    static readonly IPAddress Group = IPAddress.Parse("224.0.0.251");
    static readonly IPEndPoint Multicast = new(Group,5353);
    readonly Socket socket = new(AddressFamily.InterNetwork,SocketType.Dgram,ProtocolType.Udp);
    readonly IPAddress ip;
    readonly string name;
    readonly int index;
    readonly uint mask,network;
    volatile bool closed;
    public LocalName(IPAddress ip,string name)
    {
        this.ip=ip;
        this.name=name;
        try
        {
            var selected=NetworkInterface.GetAllNetworkInterfaces()
                .Where(n=>n.OperationalStatus==OperationalStatus.Up)
                .Select(n=>n.GetIPProperties())
                .First(p=>p.UnicastAddresses.Any(u=>u.Address.Equals(ip)));
            index=selected.GetIPv4Properties().Index;
            int bits=selected.UnicastAddresses.First(u=>u.Address.Equals(ip)).PrefixLength;
            mask=bits==0?0:uint.MaxValue << (32-bits);
            network=BinaryPrimitives.ReadUInt32BigEndian(ip.GetAddressBytes()) & mask;
            socket.ExclusiveAddressUse=false;
            socket.SetSocketOption(SocketOptionLevel.Socket,SocketOptionName.ReuseAddress,true);
            socket.SetSocketOption(SocketOptionLevel.IP,SocketOptionName.PacketInformation,true);
            socket.Bind(new IPEndPoint(IPAddress.Any,5353));
            socket.SetSocketOption(SocketOptionLevel.IP,SocketOptionName.MulticastInterface,ip.GetAddressBytes());
            socket.SetSocketOption(SocketOptionLevel.IP,SocketOptionName.AddMembership,new MulticastOption(Group,ip));
            socket.SetSocketOption(SocketOptionLevel.IP,SocketOptionName.MulticastTimeToLive,255);
            socket.Ttl=255;
            _=Task.Run(Listen);
            _=Announce();
        }
        catch {socket.Dispose();throw;}
    }
    async Task Announce()
    {
        // Send an unsolicited update so phones can discard the previous network's A record.
        Send(Answer(name,ip,[],0,false,false,30),Multicast);
        await Task.Delay(1050).ConfigureAwait(false);
        if(!closed) Send(Answer(name,ip,[],0,false,false,30),Multicast);
    }
    void Send(byte[] reply,IPEndPoint destination)
    {
        try {socket.SendTo(reply,destination);}
        catch(SocketException) { /* A disappearing Wi-Fi interface is handled by the owner. */ }
        catch(ObjectDisposedException) {}
    }
    async Task Listen()
    {
        byte[] input=new byte[9000];
        long last=0;
        int responses=0;
        while(!closed)
        {
            try
            {
                var r=await socket.ReceiveMessageFromAsync(input.AsMemory(),SocketFlags.None,new IPEndPoint(IPAddress.Any,0)).ConfigureAwait(false);
                var client=(IPEndPoint)r.RemoteEndPoint;
                if(client.Port==0 || r.PacketInformation.Interface!=index ||
                   !r.PacketInformation.Address.Equals(Group) ||
                   (BinaryPrimitives.ReadUInt32BigEndian(client.Address.GetAddressBytes()) & mask)!=network) continue;
                long now=Environment.TickCount64;
                if(now-last>1000){responses=0;last=now;}
                if(responses>=32) continue;
                var reply=Reply(input.AsSpan(0,r.ReceivedBytes),name,ip,client.Port,out bool direct);
                if(reply!=null && !closed){responses++;Send(reply,direct?client:Multicast);}
            }
            catch(ObjectDisposedException){return;}
            catch(SocketException){if(!closed) await Task.Delay(200).ConfigureAwait(false);}
        }
    }
    // Accept a simple multi-question DNS packet, including compression of subsequent names.
    static bool Match(ReadOnlySpan<byte> p, ref int pos, string name, out bool matches)
    {
        matches=true;
        int at=pos,tail=-1,chars=0,links=0;
        while(at<p.Length)
        {
            int n=p[at++];
            if(n==0)
            {
                matches&=chars==name.Length;
                pos=tail<0?at:tail;
                return true;
            }
            if((n&192)==192)
            {
                if(at>=p.Length || ++links>12) return false;
                int pointer=((n&63)<<8)|p[at];
                if(pointer<12||pointer>=at-1) return false;
                if(tail<0)tail=at+1;
                at=pointer;
                continue;
            }
            if(n>63||at+n>p.Length||chars+n>254)return false;
            if(chars!=0){matches&=chars<name.Length&&name[chars]=='.';chars++;}
            for(int i=0;i<n;i++,chars++)
            {
                int b=p[at++];
                if(b>=65&&b<=90)b+=32;
                matches&=chars<name.Length&&name[chars]==b&&b!='.';
            }
        }
        return false;
    }
    static ushort U16(ReadOnlySpan<byte> p,int i)=>BinaryPrimitives.ReadUInt16BigEndian(p[i..]);
    internal static byte[]? Reply(ReadOnlySpan<byte> p,string name,IPAddress ip,int port,out bool direct)
    {
        // Android also uses RFC 6762 section 6.7: reply to its ephemeral source port,
        // echoing its ID and question, no cache-flush bit and a short TTL.
        bool legacy=port!=5353;
        direct=legacy;
        if(p.Length<17||(p[2]&0xfa)!=0) return null;
        int count=U16(p,4),pos=12;
        if(count is < 1 or > 16)return null;
        bool wantA=false,wantV6=false,qu=true;
        for(int i=0;i<count;i++)
        {
            if(!Match(p,ref pos,name,out bool match)||pos+4>p.Length)return null;
            int type=U16(p,pos),qclass=U16(p,pos+2);
            pos+=4;
            if(!match || (qclass&32767) is not (1 or 255))
            {
                if(legacy)return null;
                continue;
            }
            if(type is not (1 or 28 or 255))continue;
            if((qclass&32768)==0)qu=false;
            wantA|=type is 1 or 255;
            wantV6|=type==28;
        }
        if(!wantA&&!wantV6)return null;
        direct|=qu;
        if(legacy&&pos>480)return null;
        return Answer(name,ip,legacy?p[..pos]:[],legacy?count:0,legacy,!wantA,legacy?8:30);
    }
    static byte[] Answer(string name,IPAddress ip,ReadOnlySpan<byte> query,int count,bool legacy,bool negative,int ttl)
    {
        using var m=new MemoryStream();
        void W(int v){m.WriteByte((byte)(v>>8));m.WriteByte((byte)v);}
        void Label()
        {
            foreach(string part in name.Split('.')){m.WriteByte((byte)part.Length);m.Write(Encoding.ASCII.GetBytes(part));}
            m.WriteByte(0);
        }
        W(legacy?U16(query,0):0);W(0x8400);W(count);
        W(negative&&legacy?0:1);W(negative&&legacy?1:0);W(0);
        if(legacy)m.Write(query[12..]);
        Label();W(negative?47:1);W(legacy?1:0x8001);W(0);W(ttl);
        if(negative)
        {
            // AAAA-only question: indicate that this host only has A records.
            W(name.Length+2+3);Label();m.WriteByte(0);m.WriteByte(1);m.WriteByte(0x40);
        }
        else {W(4);m.Write(ip.GetAddressBytes());}
        return m.ToArray();
    }
    public void Dispose()
    {
        if(closed)return;
        closed=true;
        Send(Answer(name,ip,[],0,false,false,0),Multicast);
        socket.Dispose();
    }
}
