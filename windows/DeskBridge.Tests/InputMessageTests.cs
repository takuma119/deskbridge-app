using DeskBridge.Core;
using Xunit;

namespace DeskBridge.Tests;

public class InputMessageTests
{
    [Fact]
    public void Heartbeat_RoundTrips()
    {
        byte[] bytes = InputMessages.SerializeHeartbeat();
        Assert.Equal(new byte[] { 0x05, 0x00, 0x01, 0x00 }, bytes);
        Assert.True(InputMessages.TryParse(bytes, out InputMessage? message));
        Assert.IsType<HeartbeatMessage>(message);
    }

    [Fact]
    public void ReleaseAll_RoundTrips()
    {
        byte[] bytes = InputMessages.SerializeReleaseAll();
        Assert.Equal(new byte[] { 0x06, 0x00, 0x01, 0x00 }, bytes);
        Assert.True(InputMessages.TryParse(bytes, out InputMessage? message));
        Assert.IsType<ReleaseAllMessage>(message);
    }

    [Fact]
    public void Key_RoundTrips_WithExactWireFormat()
    {
        // Cmd+C: HID 0x06, down, Commandビット
        byte[] bytes = InputMessages.SerializeKey(0x06, down: true, ModifierFlags.Command);
        Assert.Equal(
            new byte[] { 0x10, 0x00, 0x01, 0x00, 0x06, 0x00, 0x01, 0x08 },
            bytes);
        Assert.True(InputMessages.TryParse(bytes, out InputMessage? message));
        Assert.Equal(new KeyMessage(0x06, true, ModifierFlags.Command), message);
    }

    [Fact]
    public void Button_RoundTrips()
    {
        byte[] bytes = InputMessages.SerializeButton(MouseButtonId.Right, down: false, 0x1234, 0xABCD);
        Assert.Equal(
            new byte[] { 0x11, 0x00, 0x01, 0x00, 0x01, 0x00, 0x34, 0x12, 0xCD, 0xAB },
            bytes);
        Assert.True(InputMessages.TryParse(bytes, out InputMessage? message));
        Assert.Equal(new ButtonMessage(MouseButtonId.Right, false, 0x1234, 0xABCD), message);
    }

    [Fact]
    public void Wheel_RoundTrips_NegativeDeltas()
    {
        byte[] bytes = InputMessages.SerializeWheel(-120, 240, 32768, 0, WheelFlags.PixelUnits);
        Assert.True(InputMessages.TryParse(bytes, out InputMessage? message));
        Assert.Equal(
            new WheelMessage(-120, 240, 32768, 0, WheelFlags.PixelUnits),
            message);
    }

    [Fact]
    public void Move_RoundTrips()
    {
        byte[] bytes = InputMessages.SerializeMove(
            0xDEADBEEF, 65535, 1, MouseButtonsMask.Left | MouseButtonsMask.Back);
        Assert.True(InputMessages.TryParse(bytes, out InputMessage? message));
        Assert.Equal(
            new MoveMessage(0xDEADBEEF, 65535, 1, MouseButtonsMask.Left | MouseButtonsMask.Back),
            message);
    }

    [Fact]
    public void TryParse_UnknownType_ReturnsFalse()
    {
        byte[] bytes = { 0x99, 0x00, 0x01, 0x00, 0x00 };
        Assert.False(InputMessages.TryParse(bytes, out InputMessage? message));
        Assert.Null(message);
    }

    [Fact]
    public void TryParse_WrongVersion_ReturnsFalse()
    {
        byte[] bytes = InputMessages.SerializeHeartbeat();
        bytes[2] = 2;
        Assert.False(InputMessages.TryParse(bytes, out _));
    }

    [Theory]
    [InlineData(new byte[0])]
    [InlineData(new byte[] { 0x10, 0x00 })]
    [InlineData(new byte[] { 0x10, 0x00, 0x01, 0x00, 0x06 })] // Keyペイロード不足
    [InlineData(new byte[] { 0x13, 0x00, 0x01, 0x00, 0x01, 0x02, 0x03 })] // Moveペイロード不足
    public void TryParse_Truncated_ReturnsFalse(byte[] bytes)
    {
        Assert.False(InputMessages.TryParse(bytes, out _));
    }

    [Fact]
    public void TryParse_TrailingBytes_AreIgnored()
    {
        // 将来のペイロード拡張に耐える
        byte[] bytes = InputMessages.SerializeKey(0x04, true, ModifierFlags.None)
            .Concat(new byte[] { 0xFF, 0xFF })
            .ToArray();
        Assert.True(InputMessages.TryParse(bytes, out InputMessage? message));
        Assert.Equal(new KeyMessage(0x04, true, ModifierFlags.None), message);
    }
}
