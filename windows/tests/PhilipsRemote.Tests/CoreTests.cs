using System.Security.Cryptography;
using System.Text;
using PhilipsRemote.Core.JointSpace;
using PhilipsRemote.Core.Network;

namespace PhilipsRemote.Tests;

public class PrivateIpTests
{
    [Theory]
    [InlineData("192.168.1.50", true)]
    [InlineData("10.0.0.5", true)]
    [InlineData("172.16.0.5", true)]
    [InlineData("172.31.255.255", true)]
    [InlineData("172.32.0.1", false)]
    [InlineData("8.8.8.8", false)]
    [InlineData("1.2.3.4", false)]
    [InlineData("ikke-en-ip", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    public void IsPrivate_KunRfc1918(string? host, bool expected) =>
        Assert.Equal(expected, PrivateIp.IsPrivate(host));

    [Fact]
    public void EnsurePrivate_KasterVedOffentligAdresse() =>
        Assert.Throws<ArgumentException>(() => PrivateIp.EnsurePrivate("8.8.8.8"));
}

public class WakeOnLanTests
{
    [Fact]
    public void MagicPacket_Er102BytesMedKorrektStruktur()
    {
        var packet = WakeOnLan.BuildMagicPacket("00:11:22:33:44:55");
        Assert.Equal(102, packet.Length);
        Assert.All(packet.Take(6), b => Assert.Equal(0xFF, b));
        var mac = new byte[] { 0x00, 0x11, 0x22, 0x33, 0x44, 0x55 };
        for (var rep = 0; rep < 16; rep++)
            Assert.Equal(mac, packet.Skip(6 + rep * 6).Take(6).ToArray());
    }

    [Theory]
    [InlineData("00:11:22:33:44:55", "001122334455")]
    [InlineData("00-11-22-33-44-55", "001122334455")]
    [InlineData("001122334455", "001122334455")]
    public void NormalizeMac_AcceptererAlmindeligeFormater(string input, string expected) =>
        Assert.Equal(expected, WakeOnLan.NormalizeMac(input));

    [Fact]
    public void NormalizeMac_AfviserUgyldig() =>
        Assert.Throws<ArgumentException>(() => WakeOnLan.NormalizeMac("00:11:22"));

    [Fact]
    public void SubnetBroadcast_Er255IværtsSubnet() =>
        Assert.Equal("192.168.1.255", WakeOnLan.SubnetBroadcast("192.168.1.50").ToString());
}

public class DigestAuthTests
{
    private static readonly DigestAuth.Challenge Challenge =
        new("JointSpace", "simnonce123", "auth", null, "MD5");

    [Fact]
    public void ParseChallenge_LæserFelter()
    {
        var c = DigestAuth.ParseChallenge(
            "Digest realm=\"JointSpace\", nonce=\"abc123\", qop=auth, algorithm=MD5");
        Assert.Equal("JointSpace", c.Realm);
        Assert.Equal("abc123", c.Nonce);
        Assert.Equal("auth", c.Qop);
    }

    [Fact]
    public void BuildAuthorizationHeader_MatcherUafhængigBeregning()
    {
        var header = DigestAuth.BuildAuthorizationHeader(
            Challenge, "simbruger", "sim-auth-key", "GET", "/6/audio/volume",
            nc: "00000001", cnonce: "0123456789ab");

        var ha1 = Md5("simbruger:JointSpace:sim-auth-key");
        var ha2 = Md5("GET:/6/audio/volume");
        var expected = Md5($"{ha1}:simnonce123:00000001:0123456789ab:auth:{ha2}");

        Assert.Contains($"response=\"{expected}\"", header);
        Assert.Contains("username=\"simbruger\"", header);
        Assert.Contains("qop=auth", header);
    }

    private static string Md5(string s) =>
        Convert.ToHexString(MD5.HashData(Encoding.UTF8.GetBytes(s))).ToLowerInvariant();
}

public class PairingSignatureTests
{
    [Fact]
    public void ComputeSignature_ErBase64AfHexHmac()
    {
        var signature = Pairing.ComputeSignature(1_700_000_000, "1234");
        var hex = Encoding.ASCII.GetString(Convert.FromBase64String(signature));
        Assert.Equal(40, hex.Length); // SHA-1 hex
        Assert.All(hex, c => Assert.True(Uri.IsHexDigit(c)));
    }

    [Fact]
    public void ComputeSignature_ErDeterministiskOgPinAfhængig()
    {
        Assert.Equal(Pairing.ComputeSignature(42, "1234"), Pairing.ComputeSignature(42, "1234"));
        Assert.NotEqual(Pairing.ComputeSignature(42, "1234"), Pairing.ComputeSignature(42, "9999"));
    }
}
