using System.Text;
using DeskBridge.Core;
using Xunit;

namespace DeskBridge.Tests;

public class MdnsMessageTests
{
    [Fact]
    public void ServiceQuery_AsksPtrWithUnicastResponseBit()
    {
        byte[] query = MdnsMessage.BuildServiceQuery();
        // ヘッダ: ID=0, flags=0, QD=1, AN/NS/AR=0
        Assert.Equal(new byte[] { 0, 0, 0, 0, 0, 1, 0, 0, 0, 0, 0, 0 },
            query[..12]);
        // 末尾: type=PTR(12), class=IN+QU(0x8001)
        Assert.Equal(new byte[] { 0, 12, 0x80, 1 }, query[^4..]);
        Assert.Contains("_deskbridge", Encoding.ASCII.GetString(query));
    }

    [Fact]
    public void ParseResponse_AssemblesPtrSrvTxtAndAddress()
    {
        byte[] packet = BuildResponse();
        IReadOnlyList<MdnsServiceInstance> instances =
            MdnsMessage.ParseResponse(packet);
        MdnsServiceInstance instance = Assert.Single(instances);
        Assert.Equal("MyMac._deskbridge._tcp.local", instance.InstanceName);
        Assert.Equal("mymac.local", instance.HostName);
        Assert.Equal(47100, instance.Port);
        Assert.Equal("MyMac", instance.Txt["name"]);
        Assert.Equal("1", instance.Txt["protocol"]);
        Assert.Equal("192.168.1.50", Assert.Single(instance.Addresses));
    }

    [Fact]
    public void ParseResponse_PtrOnly_ReturnsInstanceWithoutAddress()
    {
        var w = new PacketWriter();
        w.Header(qd: 0, an: 1, ns: 0, ar: 0);
        w.Name("_deskbridge._tcp.local");
        w.RecordHeader(type: 12, rdLength: 0); // rdLength は後で埋める
        int rdStart = w.Position;
        w.Name("MyMac._deskbridge._tcp.local");
        w.PatchRdLength(rdStart);

        MdnsServiceInstance instance =
            Assert.Single(MdnsMessage.ParseResponse(w.ToArray()));
        Assert.Null(instance.Port);
        Assert.Empty(instance.Addresses);
    }

    [Fact]
    public void ParseResponse_GarbageAndQuery_ReturnEmpty()
    {
        Assert.Empty(MdnsMessage.ParseResponse(new byte[] { 1, 2, 3 }));
        Assert.Empty(MdnsMessage.ParseResponse(MdnsMessage.BuildServiceQuery()));
        Assert.Empty(MdnsMessage.ParseResponse(Array.Empty<byte>()));
    }

    /// <summary>PTR/SRV/TXT/A を名前圧縮付きで含む応答を組み立てる。</summary>
    private static byte[] BuildResponse()
    {
        var w = new PacketWriter();
        w.Header(qd: 0, an: 1, ns: 0, ar: 3);

        // PTR: _deskbridge._tcp.local -> MyMac._deskbridge._tcp.local
        int serviceNameOffset = w.Position;
        w.Name("_deskbridge._tcp.local");
        w.RecordHeader(type: 12, rdLength: 0);
        int rdStart = w.Position;
        w.Label("MyMac");
        w.Pointer(serviceNameOffset);
        w.PatchRdLength(rdStart);

        // SRV: MyMac._deskbridge._tcp.local -> mymac.local:47100
        int instanceNameOffset = rdStart;
        w.Pointer(instanceNameOffset);
        w.RecordHeader(type: 33, rdLength: 0);
        rdStart = w.Position;
        w.UInt16(0); // priority
        w.UInt16(0); // weight
        w.UInt16(47100);
        int hostNameOffset = w.Position;
        w.Name("mymac.local");
        w.PatchRdLength(rdStart);

        // TXT
        w.Pointer(instanceNameOffset);
        w.RecordHeader(type: 16, rdLength: 0);
        rdStart = w.Position;
        w.TxtEntry("name=MyMac");
        w.TxtEntry("protocol=1");
        w.PatchRdLength(rdStart);

        // A: mymac.local -> 192.168.1.50
        w.Pointer(hostNameOffset);
        w.RecordHeader(type: 1, rdLength: 4);
        w.Bytes(new byte[] { 10, 154, 88, 50 });

        return w.ToArray();
    }

    private sealed class PacketWriter
    {
        private readonly MemoryStream _stream = new();
        public int Position => (int)_stream.Position;

        public void Header(ushort qd, ushort an, ushort ns, ushort ar)
        {
            UInt16(0);
            UInt16(0x8400); // response + authoritative
            UInt16(qd);
            UInt16(an);
            UInt16(ns);
            UInt16(ar);
        }

        public void RecordHeader(ushort type, ushort rdLength)
        {
            UInt16(type);
            UInt16(0x8001); // class IN + cache-flush
            UInt16(0);
            UInt16(120); // TTL
            UInt16(rdLength);
        }

        public void PatchRdLength(int rdStart)
        {
            long end = _stream.Position;
            _stream.Position = rdStart - 2;
            UInt16((ushort)(end - rdStart));
            _stream.Position = end;
        }

        public void Name(string name)
        {
            foreach (string label in name.Split('.'))
                Label(label);
            _stream.WriteByte(0);
        }

        public void Label(string label)
        {
            byte[] bytes = Encoding.UTF8.GetBytes(label);
            _stream.WriteByte((byte)bytes.Length);
            _stream.Write(bytes, 0, bytes.Length);
        }

        public void Pointer(int offset) => UInt16((ushort)(0xC000 | offset));

        public void TxtEntry(string entry)
        {
            byte[] bytes = Encoding.UTF8.GetBytes(entry);
            _stream.WriteByte((byte)bytes.Length);
            _stream.Write(bytes, 0, bytes.Length);
        }

        public void UInt16(ushort value)
        {
            _stream.WriteByte((byte)(value >> 8));
            _stream.WriteByte((byte)value);
        }

        public void Bytes(byte[] bytes) => _stream.Write(bytes, 0, bytes.Length);

        public byte[] ToArray() => _stream.ToArray();
    }
}
