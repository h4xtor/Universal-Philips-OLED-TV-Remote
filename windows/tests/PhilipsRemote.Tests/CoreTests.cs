using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using PhilipsRemote.Core.Config;
using PhilipsRemote.Core.JointSpace;
using PhilipsRemote.Core.Network;

namespace PhilipsRemote.Tests;

public class TofuPinningTests
{
    [Fact]
    public void Fingerprint_Er64HexTegnOgMatcherSammeCertifikat()
    {
        using var cert = SelfSigned();
        var fp = TofuPinning.Fingerprint(cert);
        Assert.Equal(64, fp.Length);
        Assert.All(fp, c => Assert.True(Uri.IsHexDigit(c)));
        Assert.True(TofuPinning.Matches(fp, cert));
        Assert.True(TofuPinning.Matches(fp.ToUpperInvariant(), cert));
    }

    [Fact]
    public void Matches_AfviserAndetCertifikatOgManglendePin()
    {
        using var certA = SelfSigned();
        using var certB = SelfSigned();
        Assert.False(TofuPinning.Matches(TofuPinning.Fingerprint(certA), certB));
        Assert.False(TofuPinning.Matches(null, certA));
    }

    [Fact]
    public void CreateHandler_ReturnererHandler()
    {
        var handler = TofuPinning.CreateHandler(() => null, _ => { });
        Assert.NotNull(handler);
    }

    [Fact]
    public void Handler_FoersteBrugPinnerOgAccepterer()
    {
        using var cert = SelfSigned();
        string? pinned = null;
        var handler = TofuPinning.CreateHandler(() => pinned, fp => pinned = fp);
        var callback = handler.ServerCertificateCustomValidationCallback!;
        var accepted = callback(new HttpRequestMessage(), cert, null,
            System.Net.Security.SslPolicyErrors.RemoteCertificateChainErrors);
        Assert.True(accepted);
        Assert.Equal(TofuPinning.Fingerprint(cert), pinned);
    }

    [Fact]
    public void Handler_MatchendePinAccepterer_AendretCertifikatAfvises()
    {
        using var certA = SelfSigned();
        using var certB = SelfSigned();
        var fpA = TofuPinning.Fingerprint(certA);
        var handler = TofuPinning.CreateHandler(() => fpA,
            _ => Assert.Fail("onFirstUse må ikke kaldes, når der findes en pin."));
        var callback = handler.ServerCertificateCustomValidationCallback!;
        Assert.True(callback(new HttpRequestMessage(), certA, null,
            System.Net.Security.SslPolicyErrors.RemoteCertificateChainErrors));
        Assert.False(callback(new HttpRequestMessage(), certB, null,
            System.Net.Security.SslPolicyErrors.RemoteCertificateChainErrors));
    }

    [Fact]
    public void Handler_UdenCertifikatfejlAcceptererAltid()
    {
        using var cert = SelfSigned();
        var handler = TofuPinning.CreateHandler(() => "0000",
            _ => Assert.Fail("onFirstUse må ikke kaldes uden certifikatfejl."));
        var callback = handler.ServerCertificateCustomValidationCallback!;
        Assert.True(callback(new HttpRequestMessage(), cert, null,
            System.Net.Security.SslPolicyErrors.None));
    }

    private static X509Certificate2 SelfSigned()
    {
        using var rsa = RSA.Create(2048);
        var req = new CertificateRequest("CN=Test-TV", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        return req.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));
    }
}

public class TvConfigTests
{
    [Fact]
    public void SaveOgLoad_BevarerCredentialsOgPinnedFingerprint()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"philips-test-{Guid.NewGuid():N}");
        try
        {
            var config = new TvConfig("192.168.1.50", "00:11:22:33:44:55", "device-id-1", "auth-key-1", "aabbcc");
            config.Save(dir);
            var loaded = TvConfig.Load(dir);
            Assert.Equal("192.168.1.50", loaded.Host);
            Assert.Equal("00:11:22:33:44:55", loaded.MacAddress);
            Assert.Equal("device-id-1", loaded.Username);
            Assert.Equal("auth-key-1", loaded.AuthKey);
            Assert.Equal("aabbcc", loaded.PinnedFingerprint);
            Assert.True(loaded.HasCredentials);
        }
        finally
        {
            if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void WithPinnedFingerprint_NulstillerPinnen()
    {
        var config = new TvConfig("192.168.1.50", null, null, null, "aabbcc");
        var cleared = config.WithPinnedFingerprint(null);
        Assert.Null(cleared.PinnedFingerprint);
        Assert.Equal("192.168.1.50", cleared.Host);
    }

    [Fact]
    public void Load_KasterVedManglendeHost()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"philips-test-{Guid.NewGuid():N}");
        try
        {
            Assert.Throws<InvalidOperationException>(() => TvConfig.Load(dir));
        }
        finally
        {
            if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true);
        }
    }
}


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
