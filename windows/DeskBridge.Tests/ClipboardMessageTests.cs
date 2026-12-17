using DeskBridge.Core;
using Xunit;

namespace DeskBridge.Tests;

public class ClipboardMessageTests
{
    [Fact]
    public void Begin_RoundTrips()
    {
        byte[] bytes = ClipboardMessages.SerializeBegin(7, ClipboardKind.Files, 2, 123456);
        Assert.True(ClipboardMessages.TryParse(bytes, out ClipboardMessage? m));
        Assert.Equal(new ClipboardBeginMessage(7, ClipboardKind.Files, 2, 123456), m);
    }

    [Fact]
    public void FileBegin_RoundTrips_WithJapaneseName()
    {
        byte[] bytes = ClipboardMessages.SerializeFileBegin(3, 1, 999, "資料.pdf");
        Assert.True(ClipboardMessages.TryParse(bytes, out ClipboardMessage? m));
        Assert.Equal(new ClipboardFileBeginMessage(3, 1, 999, "資料.pdf"), m);
    }

    [Fact]
    public void Chunk_RoundTrips()
    {
        byte[] data = { 1, 2, 3, 250 };
        byte[] bytes = ClipboardMessages.SerializeChunk(9, 42, data);
        Assert.True(ClipboardMessages.TryParse(bytes, out ClipboardMessage? m));
        var chunk = Assert.IsType<ClipboardChunkMessage>(m);
        Assert.Equal(9u, chunk.TransferId);
        Assert.Equal(42u, chunk.Seq);
        Assert.Equal(data, chunk.Data);
    }

    [Fact]
    public void End_And_Progress_RoundTrip()
    {
        byte[] hash = new byte[32];
        hash[0] = 0xAB;
        Assert.True(ClipboardMessages.TryParse(
            ClipboardMessages.SerializeEnd(5, hash), out ClipboardMessage? end));
        Assert.Equal(hash, Assert.IsType<ClipboardEndMessage>(end).Sha256);
        Assert.True(ClipboardMessages.TryParse(
            ClipboardMessages.SerializeProgress(5, 777), out ClipboardMessage? prog));
        Assert.Equal(new ClipboardProgressMessage(5, 777), prog);
    }

    [Theory]
    [InlineData("../../etc/passwd", "passwd")]
    [InlineData("..\\..\\evil.exe", "evil.exe")]
    [InlineData("/tmp/x.txt", "x.txt")]
    [InlineData("..", "file")]
    [InlineData("", "file")]
    [InlineData("CON.txt", "_CON.txt")]
    [InlineData("a<b>c.txt", "abc.txt")]
    public void SanitizeFileName_StripsTraversal(string input, string expected)
        => Assert.Equal(expected, ClipboardMessages.SanitizeFileName(input));

    [Fact]
    public void UnknownType_IsIgnored()
    {
        byte[] bytes = { 0x99, 0x00, 0x01, 0x00, 1, 2, 3 };
        Assert.False(ClipboardMessages.TryParse(bytes, out _));
    }

    [Fact]
    public void OversizedChunk_IsRejected()
    {
        byte[] bytes = ClipboardMessages.SerializeChunk(
            1, 0, new byte[ClipboardMessages.MaxChunkBytes + 1]);
        Assert.False(ClipboardMessages.TryParse(bytes, out _));
    }

    [Fact]
    public void DropTarget_RoundTrips()
    {
        byte[] bytes = ClipboardMessages.SerializeDropTarget(42, 32768, 65535);
        Assert.True(ClipboardMessages.TryParse(bytes, out ClipboardMessage? message));
        var drop = Assert.IsType<ClipboardDropTargetMessage>(message);
        Assert.Equal(42u, drop.TransferId);
        Assert.Equal((ushort)32768, drop.X);
        Assert.Equal((ushort)65535, drop.Y);
    }
}
