using PhilipsRemote.Core.Network;

namespace PhilipsRemote.Tests;

/// <summary>
/// Tests for automatisk TV-søgning (SSDP). Parsing, match og request-format
/// er rene funktioner og testes direkte. Netværksdelen (UDP send/modtag)
/// kan IKKE testes på denne VM: UDP-afsendelse er blokeret på OS-niveau
/// ("Permission denied", verificeret med et minimalt testprogram) — og et
/// rigtigt TV svarer ikke her. Multicast-svaret fra et fysisk TV kræver
/// derfor stadig fysisk TV-verifikation.
/// </summary>
public class DiscoveryTests
{
    private const string PhilipsResponse =
        "HTTP/1.1 200 OK\r\n" +
        "CACHE-CONTROL: max-age=1800\r\n" +
        "LOCATION: http://192.168.1.50:1925/dmr.xml\r\n" +
        "SERVER: Linux/2.6.35 UPnP/1.0 PhilipsIntelSDK/1.4\r\n" +
        "ST: urn:schemas-upnp-org:device:MediaRenderer:1\r\n" +
        "USN: uuid:12345678-1234-1234-1234-123456789012::urn:schemas-upnp-org:device:MediaRenderer:1\r\n" +
        "\r\n";

    [Fact]
    public void BuildSearchRequest_IndeholderMSearchOgMulticastHost()
    {
        var request = TvDiscovery.BuildSearchRequest("urn:schemas-upnp-org:device:MediaRenderer:1");
        Assert.StartsWith("M-SEARCH * HTTP/1.1", request);
        Assert.Contains("HOST: 239.255.255.250:1900", request);
        Assert.Contains("MAN: \"ns=01\"", request);
        Assert.Contains("ST: urn:schemas-upnp-org:device:MediaRenderer:1", request);
    }

    [Fact]
    public void ParseResponse_PhilipsTv_ReturnererHostOgLocation()
    {
        var tv = TvDiscovery.ParseResponse(PhilipsResponse);
        Assert.NotNull(tv);
        Assert.Equal("192.168.1.50", tv!.Host);
        Assert.Equal("http://192.168.1.50:1925/dmr.xml", tv.Location);
        Assert.Contains("Philips", tv.Server);
    }

    [Fact]
    public void ParseResponse_IkkePhilips_ReturnererNull()
    {
        var other = PhilipsResponse.Replace("PhilipsIntelSDK/1.4", "GenericSDK/1.0");
        Assert.Null(TvDiscovery.ParseResponse(other));
    }

    [Fact]
    public void ParseResponse_ManglendeLocation_ReturnererNull()
    {
        var noLocation = PhilipsResponse.Replace("LOCATION: http://192.168.1.50:1925/dmr.xml\r\n", "");
        Assert.Null(TvDiscovery.ParseResponse(noLocation));
    }

    [Fact]
    public void ParseResponse_OffentligAdresse_ReturnererNull()
    {
        var publicIp = PhilipsResponse.Replace("192.168.1.50", "8.8.8.8");
        Assert.Null(TvDiscovery.ParseResponse(publicIp));
    }

    [Fact]
    public void ParseResponse_SmaaBogstaverIHeaders_ParsesAlligevel()
    {
        var lower = PhilipsResponse
            .Replace("LOCATION:", "location:")
            .Replace("SERVER:", "server:");
        var tv = TvDiscovery.ParseResponse(lower);
        Assert.NotNull(tv);
        Assert.Equal("192.168.1.50", tv!.Host);
    }

    [Theory]
    [InlineData("")]
    [InlineData("ikke et SSDP-svar")]
    [InlineData("HTTP/1.1 200 OK\r\nLOCATION: http://192.168.1.50:1925/dmr.xml\r\n\r\n")]
    public void ParseResponse_UgyldigtSvar_ReturnererNull(string response) =>
        Assert.Null(TvDiscovery.ParseResponse(response));
}
