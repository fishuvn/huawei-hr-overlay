using HuaweiHROverlay.Core;
using Xunit;

namespace HuaweiHROverlay.Tests;

public sealed class BleHrPacketParserTests
{
    [Theory]
    [InlineData(new byte[] { 0x00, 72 }, 72)]
    [InlineData(new byte[] { 0x06, 128 }, 128)] // sensor contact bits set, 8-bit BPM
    [InlineData(new byte[] { 0x10, 95, 0x20, 0x03 }, 95)] // RR-interval flag + extra bytes
    [InlineData(new byte[] { 0x00, 1 }, 1)]
    [InlineData(new byte[] { 0x00, 255 }, 255)]
    public void TryParseBpm_Valid8BitPackets_ReturnsTrueAndBpm(byte[] payload, int expected)
    {
        bool ok = BleHrPacketParser.TryParseBpm(payload, out int bpm);

        Assert.True(ok);
        Assert.Equal(expected, bpm);
    }

    [Theory]
    [InlineData(new byte[] { 0x01, 0x90, 0x00 }, 144)] // 16-bit LE = 144
    [InlineData(new byte[] { 0x01, 0x2C, 0x01 }, 300)] // 16-bit LE = 300 (upper bound)
    [InlineData(new byte[] { 0x11, 0x00, 0x01, 0x10, 0x03 }, 256)] // 16-bit + RR payload
    public void TryParseBpm_Valid16BitPackets_ReturnsTrueAndBpm(byte[] payload, int expected)
    {
        bool ok = BleHrPacketParser.TryParseBpm(payload, out int bpm);

        Assert.True(ok);
        Assert.Equal(expected, bpm);
    }

    [Theory]
    [InlineData(new byte[] { })]
    [InlineData(new byte[] { 0x00 })]
    [InlineData(new byte[] { 0x01, 0x50 })] // 16-bit flag set but only 2 bytes total
    [InlineData(new byte[] { 0x00, 0x00 })] // 0 BPM invalid
    [InlineData(new byte[] { 0x01, 0x00, 0x00 })] // 0 BPM 16-bit invalid
    [InlineData(new byte[] { 0x01, 0x2D, 0x01 })] // 301 BPM > upper bound
    [InlineData(new byte[] { 0x01, 0xFF, 0xFF })] // 65535 BPM invalid
    public void TryParseBpm_InvalidOrMalformedPackets_ReturnsFalse(byte[] payload)
    {
        bool ok = BleHrPacketParser.TryParseBpm(payload, out _);

        Assert.False(ok);
    }
}
